#!/usr/bin/env bash
# 部署驗收：以假資料在獨立的 Compose 專案驗證乾淨部署、持久化、匯入、備份、還原、升級回復與清除。
# 會刪除 nextcuex-test 與 nextcuex-test-restore 的資料卷，不使用 deploy/.env，也不碰正式專案。
set -euo pipefail
cd "$(dirname "$0")/.."

MAIN=nextcuex-test RESTORE=nextcuex-test-restore
work=$(mktemp -d)
offsite=$(mktemp -d)
# 以本機程序代替 SSH，實際走 rsync 的遠端流程，但不需要另一台裝置
printf '#!/bin/sh\nshift\nexec sh -c "$*"\n' > "$work/fake-ssh"
chmod +x "$work/fake-ssh"
export RSYNC_RSH="$work/fake-ssh"
token=$(openssl rand -hex 32)
printf 'NextCueX__Clients__0__Name=deploy-test\nNextCueX__Clients__0__Token=%s\nNextCueX__Clients__0__Access=ReadWrite\n' "$token" > "$work/env"
export COMPOSE_ENV_FILES=/dev/null NEXTCUEX_ENV_FILE="$work/env" NEXTCUEX_VERSION=0.0.1 NEXTCUEX_PORT=5190 COMPOSE_PROJECT_NAME=$MAIN

compose() { docker compose --progress quiet -f deploy/compose.yaml "$@"; }
use() { export COMPOSE_PROJECT_NAME=$1 NEXTCUEX_PORT=$2; }
api() { curl -sS --fail-with-body -H "Authorization: Bearer $token" -H 'Content-Type: application/json' "http://127.0.0.1:$NEXTCUEX_PORT$1" "${@:2}"; }
step() { printf '\n== %s\n' "$*"; }
fail() { echo "失敗：$*" >&2; exit 1; }
same() { [ "$2" = "$3" ] || fail "$1：預期 $2，實際 $3"; echo "通過：$1"; }
total() { api /api/tasks | jq .total; }
# 容器重建後日誌會消失，因此每次重建前先收集。
save_logs() { compose logs app >> "$work/logs" 2>/dev/null; }
# 確認命令失敗，且原因符合預期。
refuses() {
    if "${@:3}" > "$work/refused" 2>&1; then fail "$1：不應成功"; fi
    grep -q "$2" "$work/refused" || { cat "$work/refused"; fail "$1：失敗原因不符"; }
    echo "通過：$1"
}
in_volume() { compose run --rm -T --entrypoint sh app -c "$1"; }
remove_projects() {
    COMPOSE_PROJECT_NAME=$MAIN compose down -v --remove-orphans
    COMPOSE_PROJECT_NAME=$RESTORE compose down -v --remove-orphans
}
cleanup() {
    status=$?
    [ $status = 0 ] || { use $MAIN 5190; compose logs --tail 30 app || true; }
    remove_projects || true
    docker image rm -f nextcuex:0.0.1 nextcuex:0.0.2 >/dev/null 2>&1 || true
    rm -rf "$work" "$offsite"
}
trap cleanup EXIT
remove_projects

step "Compose 設定"
compose config --quiet
compose config --format json > "$work/config.json"
same "只發布到 127.0.0.1" 127.0.0.1 "$(jq -r '[.services[].ports[].host_ip] | unique | join(",")' "$work/config.json")"
same "資料卷隨專案命名且非 external" "${MAIN}_backups,${MAIN}_data" \
    "$(jq -r '[.volumes[] | if .external then "external" else .name end] | sort | join(",")' "$work/config.json")"

step "乾淨部署"
compose up -d --build --wait
same "實際綁定位址" 127.0.0.1:5190 "$(compose port app 5180)"
same "非 root 執行" 1654 "$(compose exec -T app id -u)"
same "未帶 token 回 401" 401 "$(curl -s -o /dev/null -w '%{http_code}' http://127.0.0.1:5190/api/tasks)"
same "版本" 0.0.1 "$(api /api/status | jq -r .version)"

step "重建容器後資料仍在"
api /api/tasks -d '{"requestId":"t1","title":"部署測試：更新憑證","dueDate":"2027-01-01"}' >/dev/null
api /api/tasks/1/status -d '{"requestId":"t2","expectedVersion":1,"status":"Done"}' >/dev/null
save_logs
compose down
compose up -d --wait
same "原編號與狀態" "部署測試：更新憑證 Done 2027-01-01 週五" "$(api /api/tasks/1 | jq -r '.task | "\(.title) \(.status) \(.dueDate) \(.dueWeekday)"')"
same "歷程與來源" "Created:deploy-test,StatusChanged:deploy-test" "$(api /api/tasks/1/events | jq -r '[.events[] | "\(.type):\(.client)"] | join(",")')"

step "匯入"
samples=trials/p0-markdown/samples
scripts/admin.sh import < $samples/md-001-006.md > "$work/preview"
same "預覽不寫入" 1 "$(total)"
refuses "拒絕無效來源" "整批不寫入" scripts/admin.sh import --commit < $samples/invalid.md
same "無效來源零寫入" 1 "$(total)"
scripts/admin.sh import --commit < $samples/md-001-006.md >> "$work/preview"
same "匯入六筆" 7 "$(total)"
scripts/admin.sh import --commit < $samples/md-001-006.md >> "$work/preview"
same "重複匯入新增零筆" 7 "$(total)"

step "備份與異機副本"
for _ in $(seq 30); do api /api/status | jq -e .lastBackupAtUtc >/dev/null && break; sleep 1; done
same "排程已自動備份" 1 "$(in_volume 'ls /backups/*-daily.db | wc -l' | tr -d ' ')"
name=$(scripts/admin.sh backup | sed -n 's/^備份完成：//p')
same "備份檔權限" "600 700" "$(in_volume "stat -c %a /backups/$name /backups | xargs")"
same "未啟用異機備份時不警告" "" "$(api /api/status | jq -r '.warnings | join(",")')"
refuses "本機目錄不算異機" "不在網路磁碟上" scripts/copy-backups.sh "$PWD"
refuses "目的地不存在時不會建立" "不存在" scripts/copy-backups.sh "$work/not-mounted/backup"
[ ! -e "$work/not-mounted" ] || fail "不應建立目的地目錄"
same "失敗時不視為已送達" null "$(api /api/status | jq -r .lastCopiedAtUtc)"
compose exec -T app touch -d '2020-01-01 00:00' /backups/.copied
same "曾送達但已中斷時警告" BACKUP_COPY_STALE "$(api /api/status | jq -r '.warnings | join(",")')"
scripts/copy-backups.sh "offsite:$offsite/"
same "再次送達後警告解除" "" "$(api /api/status | jq -r '.warnings | join(",")')"
same "副本內容相同" "$(in_volume "sha256sum < /backups/$name")" "$(sha256sum < "$offsite/$name")"

step "由異機副本還原到獨立環境"
original=$(in_volume 'cat /data/nextcuex.db* | sha256sum')
use $RESTORE 5191
scripts/admin.sh restore "$offsite/$name" | tee "$work/restore"
grep -q '待辦 7 筆、歷程 8 筆' "$work/restore" || fail "還原筆數不符"
compose up -d --wait
same "中文與期限" "更新 NAS 憑證 2026-12-26 週六" "$(api /api/tasks/2 | jq -r '.task | "\(.title) \(.dueDate) \(.dueWeekday)"')"
api /mcp -H 'Accept: application/json, text/event-stream' \
    -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"create_task","arguments":{"title":"還原後由 MCP 新增","requestId":"mcp-1"}}}' > "$work/mcp"
same "還原後由 MCP 新增" "還原後由 MCP 新增" "$(api /api/tasks/8 | jq -r .task.title)"
refuses "已有資料時不還原" "目的地已有資料庫" scripts/admin.sh restore "$offsite/$name"
save_logs
compose down -v
use $MAIN 5190
same "正式副本未改變" "$original" "$(in_volume 'cat /data/nextcuex.db* | sha256sum')"

step "升級失敗後以舊映像與升級前備份回復"
before=$(scripts/admin.sh backup | sed -n 's/^備份完成：//p')
save_logs
# 模擬新版本在遷移途中弄壞資料庫後結束
printf 'FROM nextcuex:0.0.1\nENTRYPOINT ["sh", "-c", "echo broken > /data/nextcuex.db; exit 1"]\n' | docker build -q -t nextcuex:0.0.2 - >/dev/null
if NEXTCUEX_VERSION=0.0.2 compose up -d --wait --no-build 2>/dev/null; then fail "損壞的版本不應啟動成功"; fi
compose stop
scripts/admin.sh restore "$before" --replace
compose up -d --wait --no-build
same "回復後的版本與筆數" "0.0.1 7" "$(api /api/status | jq -r .version) $(total)"
same "被換下的檔案仍保留" broken "$(in_volume 'cat /data/replaced/*/nextcuex.db')"

step "清除誤存的機密"
api /api/tasks -d '{"requestId":"s1","title":"NAS 登入","notes":"假機密-hunter2"}' >/dev/null
tainted=$(scripts/admin.sh backup | sed -n 's/^備份完成：//p')
printf '%s\n' '- NAS 登入' > "$work/export.md"
[ "$(in_volume 'cat /data/nextcuex.db* | grep -c hunter2 || true')" -gt 0 ] || fail "清除前應找得到內容，檢查方式無效"
refuses "未確認不清除" "已取消" scripts/admin.sh purge 8 <<< n
compose up -d --wait
same "取消後資料不變" "假機密-hunter2" "$(api /api/tasks/8 | jq -r .task.notes)"
echo 8 | scripts/admin.sh purge 8 "$work/export.md" > "$work/purge" 2>/dev/null
compose up -d --wait
same "已查不到" 404 "$(curl -s -o /dev/null -w '%{http_code}' -H "Authorization: Bearer $token" http://127.0.0.1:5190/api/tasks/8)"
same "資料庫檔案無殘留" 0 "$(in_volume 'cat /data/nextcuex.db* | grep -c hunter2 || true')"
grep -q "/backups/$tainted" "$work/purge" || fail "未列出仍含舊內容的備份"
grep -q "export.md" "$work/purge" || fail "未列出仍含舊內容的匯出檔"
if grep -q hunter2 "$work/purge"; then fail "清除過程顯示了機密"; fi
echo "通過：列出備份與匯出檔，未顯示機密"

step "日誌不含憑證與待辦內容"
save_logs
grep -q 每日備份完成 "$work/logs" || fail "沒有收集到日誌，檢查無效"
for secret in "$token" hunter2 憑證 "NAS 登入"; do
    if grep -qF -- "$secret" "$work/logs"; then fail "日誌出現敏感內容"; fi
done
echo "通過：日誌檢查"

printf '\n部署驗收全部通過\n'
