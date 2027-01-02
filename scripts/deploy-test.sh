#!/usr/bin/env bash
# 部署驗收：以假資料在獨立的 Compose 專案驗證乾淨部署、持久化、匯入、後台、備份、還原、升級、回退、清除、通知與 Portainer 設定。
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
export COMPOSE_ENV_FILES=/dev/null NEXTCUEX_ENV_FILE="$work/env" NEXTCUEX_VERSION=0.0.1 NEXTCUEX_PORT=5190 NTFY_PORT=5193 COMPOSE_PROJECT_NAME=$MAIN

# 後台：由主機連入時，容器看到的來源是 Docker 的閘道
export NEXTCUEX_ADMIN_HOST=127.0.0.1 NEXTCUEX_ADMIN_BIND=127.0.0.1 NEXTCUEX_ADMIN_PORT=5195 NEXTCUEX_ADMIN_SOURCES='172.16.0.0/12;192.168.0.0/16;10.0.0.0/8'
export NEXTCUEX_ADMIN_CERTIFICATE="$work/admin.crt" NEXTCUEX_ADMIN_KEY="$work/admin.key"
# main 上尚無後台的最後一版，用來驗證真正的升級與回退
OLD_COMMIT=6074d9e243664cbe82728294c98e75186a44df93

compose() { docker compose --progress quiet -f deploy/compose.yaml "$@"; }
compose_admin() { compose -f deploy/compose.admin.yaml "$@"; }
compose_notify() { compose -f deploy/compose.notify.yaml "$@"; }
# 與 Portainer 相同：設定檔放在獨立目錄，旁邊有由環境變數產生的 stack.env
compose_portainer() { docker compose --progress quiet --env-file "$work/portainer/stack.env" -f "$work/portainer/compose.yaml" "$@"; }
csrf= cacert="$work/admin.crt"
admin() {
    curl -sS --cacert "$cacert" -b "$work/jar" -c "$work/jar" -H "Origin: https://127.0.0.1:5195" -H "X-CSRF-Token: $csrf" \
        -H 'Content-Type: application/json' "https://127.0.0.1:5195$1" "${@:2}"
}
admin_code() { admin "$1" -o /dev/null -w '%{http_code}' "${@:2}"; }
# 以指定 token 讀取待辦的狀態碼
access() { curl -s -o /dev/null -w '%{http_code}' -H "Authorization: Bearer $1" "http://127.0.0.1:$NEXTCUEX_PORT/api/tasks"; }
use() { export COMPOSE_PROJECT_NAME=$1 NEXTCUEX_PORT=$2; }
api() { curl -sS --fail-with-body -H "Authorization: Bearer $token" -H 'Content-Type: application/json' "http://127.0.0.1:$NEXTCUEX_PORT$1" "${@:2}"; }
step() { printf '\n== %s\n' "$*"; }
fail() { echo "失敗：$*" >&2; exit 1; }
same() { [ "$2" = "$3" ] || fail "$1：預期 $2，實際 $3"; echo "通過：$1"; }
total() { api /api/tasks | jq .total; }
# 容器重建後日誌會消失，因此每次重建前先收集。
save_logs() { compose_notify logs >> "$work/logs" 2>/dev/null; }
# 確認命令失敗，且原因符合預期。
refuses() {
    if "${@:3}" > "$work/refused" 2>&1; then fail "$1：不應成功"; fi
    grep -q "$2" "$work/refused" || { cat "$work/refused"; fail "$1：失敗原因不符"; }
    echo "通過：$1"
}
in_volume() { compose run --rm -T --entrypoint sh app -c "$1"; }
FAKE_NTFY=$RESTORE-fake-ntfy
remove_projects() {
    docker rm -f $FAKE_NTFY >/dev/null 2>&1 || true
    COMPOSE_PROJECT_NAME=$MAIN compose_notify down -v --remove-orphans
    COMPOSE_PROJECT_NAME=$RESTORE compose down -v --remove-orphans
}
cleanup() {
    status=$?
    [ $status = 0 ] || { use $MAIN 5190; compose logs --tail 30 app || true; }
    remove_projects || true
    # 資料夾由 UID 1654 擁有，須以容器內的 root 刪除
    [ ! -d "$work/storage" ] || docker run --rm --user 0 -v "$work:/work" --entrypoint rm nextcuex:0.0.1 -rf /work/storage || true
    docker image rm -f nextcuex:0.0.0 nextcuex:0.0.1 nextcuex:0.0.2 >/dev/null 2>&1 || true
    rm -rf "$work" "$offsite"
}
trap cleanup EXIT
remove_projects

step "Compose 設定"
compose config --quiet
same "主檔不含 ntfy，留有舊的 COMPOSE_PROFILES 也一樣" "app backups,data,keys" \
    "$(COMPOSE_PROFILES=notify compose config --format json | jq -r '"\(.services | keys | join(",")) \(.volumes | keys | join(","))"')"
compose_notify config --format json > "$work/config.json"
same "只發布到 127.0.0.1" 127.0.0.1 "$(jq -r '[.services[].ports[].host_ip] | unique | join(",")' "$work/config.json")"
same "資料卷隨專案命名且非 external" "${MAIN}_backups,${MAIN}_data,${MAIN}_keys,${MAIN}_ntfy" \
    "$(jq -r '[.volumes[] | if .external then "external" else .name end] | sort | join(",")' "$work/config.json")"
same "預設不發布後台" 5180,80 "$(jq -r '[.services[].ports[].target] | unique | reverse | join(",")' "$work/config.json")"
same "後台只綁定指定位址" 127.0.0.1:5195 "$(compose_admin config --format json | jq -r '.services.app.ports[] | select(.target == 5182) | "\(.host_ip):\(.published)"')"
mkdir "$work/portainer"
cp deploy/portainer/compose.yaml "$work/portainer/"
cat > "$work/portainer/stack.env" <<EOF_ENV
NEXTCUEX_IMAGE=nextcuex:0.0.1
NEXTCUEX_STORAGE=$work/storage
NEXTCUEX_ADMIN_HOST=127.0.0.1
NEXTCUEX_ADMIN_BIND=127.0.0.1
NEXTCUEX_ADMIN_SOURCES=$NEXTCUEX_ADMIN_SOURCES
EOF_ENV
# 兩份設定只允許映像來源、環境檔與存放位置不同
shared() { jq -S '.services.app | del(.build, .image, .pull_policy, .volumes)
    | .environment |= with_entries(select((.key | startswith("NextCueX__Admin__")) and .value != ""))'; }
NEXTCUEX_ADMIN_CERTIFICATE='' NEXTCUEX_ADMIN_KEY='' compose_admin config --format json | shared > "$work/basic.json"
compose_portainer config --format json | shared > "$work/portainer.json"
jq -e '.read_only and .healthcheck and .logging and (.environment | length == 3)' "$work/basic.json" > /dev/null || fail "沒有取得要比對的設定，檢查無效"
diff "$work/basic.json" "$work/portainer.json" || fail "Portainer 與基本部署的設定不一致"
echo "通過：Portainer 與基本部署的設定一致"

step "乾淨部署"
compose up -d --build --wait
same "實際綁定位址" 127.0.0.1:5190 "$(compose port app 5180)"
same "非 root 執行" 1654 "$(compose exec -T app id -u)"
same "未帶 token 回 401" 401 "$(curl -s -o /dev/null -w '%{http_code}' http://127.0.0.1:5190/api/tasks)"
same "版本" 0.0.1 "$(api /api/status | jq -r .version)"

step "重建容器後資料仍在"
api /api/tasks -d '{"requestId":"t1","title":"部署測試：更新憑證","dueDate":"2027-01-01"}' >/dev/null
api /api/tasks/1/status -d '{"requestId":"t2","expectedVersion":1,"status":"Done"}' >/dev/null
same "手機頁預設關閉" 404 "$(curl -s -o /dev/null -w '%{http_code}' http://127.0.0.1:5190/)"
echo 'NextCueX__AllowedOrigins=http://127.0.0.1:5190' >> "$work/env"
sed -i '/^NextCueX__Clients__/d' "$work/env" # 首次啟動已匯入，之後的步驟都不再依賴
save_logs
compose down
compose up -d --wait
same "移除舊設定後原 token 仍可使用" 200 "$(access "$token")"
same "原編號與狀態" "部署測試：更新憑證 Done 2027-01-01 週五" "$(api /api/tasks/1 | jq -r '.task | "\(.title) \(.status) \(.dueDate) \(.dueWeekday)"')"
same "歷程與來源" "Created:deploy-test,StatusChanged:deploy-test" "$(api /api/tasks/1/events | jq -r '[.events[] | "\(.type):\(.client)"] | join(",")')"

step "手機頁"
# 寫入使用過時的版本，通過來源檢查時回 409，不會改變資料
from_origin() { curl -s -o /dev/null -w '%{http_code}' -H "Authorization: Bearer $token" -H 'Content-Type: application/json' -H "Origin: $1" \
    http://127.0.0.1:5190/api/tasks/1/status -d '{"requestId":"w1","expectedVersion":1,"status":"Todo"}'; }
for file in / /app.js /js/{api,ui,tasks,filter,organize,reminders,reminder-sheet,editor,conflict}.js /app.css /digits.ttf /icon.svg; do
    same "提供 $file" 200 "$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:5190$file")"
    same "其他網址不提供 $file" 404 "$(curl -s -o /dev/null -w '%{http_code}' "http://localhost:5190$file")"
done
same "接受來自手機頁的寫入" 409 "$(from_origin http://127.0.0.1:5190)"
same "拒絕其他網頁的寫入" 403 "$(from_origin http://localhost:5190)"

step "匯入"
samples=tests/NextCueX.Tests/samples
scripts/admin.sh import < $samples/md-001-006.md > "$work/preview"
same "預覽不寫入" 1 "$(total)"
refuses "拒絕無效來源" "整批不寫入" scripts/admin.sh import --commit < $samples/invalid.md
same "無效來源零寫入" 1 "$(total)"
scripts/admin.sh import --commit < $samples/md-001-006.md >> "$work/preview"
same "匯入六筆" 7 "$(total)"
scripts/admin.sh import --commit < $samples/md-001-006.md >> "$work/preview"
same "重複匯入新增零筆" 7 "$(total)"

step "後台"
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 2 -keyout "$work/admin.key" -out "$work/admin.crt" \
    -subj /CN=nextcuex-test -addext 'subjectAltName=IP:127.0.0.1' 2>/dev/null
chmod 644 "$work/admin.key" # 只在測試使用。正式環境改為由 UID 1654 擁有
password=$(openssl rand -hex 12)
(umask 077; printf '%s' "$password" > "$work/password")
scripts/admin.sh admin-init "$work/password" > /dev/null 2>&1
refuses "不可重複建立管理員" "管理員已存在" scripts/admin.sh admin-init "$work/password"
same "管理命令不產生後台憑證" 0 "$(in_volume 'ls /keys | grep -c admin.pem || true')"
save_logs
generated() { NEXTCUEX_ADMIN_CERTIFICATE='' NEXTCUEX_ADMIN_KEY='' compose_admin "$@"; }
served() { openssl s_client -connect 127.0.0.1:5195 </dev/null 2>/dev/null | openssl x509 -noout -fingerprint -sha256 | sed 's/.*=//; s/://g' | tr A-F a-f; }
generated up -d --wait
compose exec -T app cat /keys/admin.pem > "$work/generated.pem"
generated_key=$(sed -n '/PRIVATE KEY/{n;p;q}' "$work/generated.pem")
sed -i '/BEGIN PRIVATE KEY/,$d' "$work/generated.pem"
fingerprint=$(served)
same "未設定憑證時自動產生，並可用來驗證連線" 200 "$(curl -sS --cacert "$work/generated.pem" -o /dev/null -w '%{http_code}' https://127.0.0.1:5195/admin/)"
same "日誌列出相同的指紋" 1 "$(compose logs app | grep -cF "指紋：$fingerprint")"
same "後台憑證只有服務可讀取" "600 1654" "$(compose exec -T app stat -c '%a %u' /keys/admin.pem)"
save_logs
generated up -d --wait --force-recreate
same "重建後沿用同一張憑證" "$fingerprint" "$(served)"
save_logs
NEXTCUEX_ADMIN_KEY='' refuses "只設定憑證而沒有私鑰" "NextCueX:Admin:KeyFile" compose_admin run --rm app
compose_admin up -d --wait
same "改用自備憑證" "$(openssl x509 -in "$work/admin.crt" -noout -fingerprint -sha256 | sed 's/.*=//; s/://g' | tr A-F a-f)" "$(served)"
same "HTTPS 可開啟登入頁" 200 "$(admin_code /admin/)"
for file in theme.js app.js js/{api,ui,clients,notifications,summaries,deliveries,overview,pages}.js app.css icon.svg icon-dark.svg; do same "提供後台 $file" 200 "$(admin_code "/admin/$file")"; done
same "原埠沒有後台" "404 404" "$(for path in /admin/ /admin/api/session; do curl -s -o /dev/null -w '%{http_code} ' "http://127.0.0.1:5190$path"; done | xargs)"
same "後台埠沒有待辦" 404 "$(admin_code /api/tasks -H "Authorization: Bearer $token")"
same "後台埠不接受 HTTP" 000 "$(curl -s -o /dev/null -w '%{http_code}' http://127.0.0.1:5195/admin/ || true)"
same "經代理轉送的請求被拒絕" 403 "$(admin_code /admin/ -H 'X-Forwarded-For: 192.168.1.2')"
same "其他網域被拒絕" 403 "$(admin_code /admin/ -H 'Host: example.com')"
same "未登入不可讀取" 401 "$(admin_code /admin/api/clients)"
same "Client 的 token 不可登入後台" 401 "$(admin_code /admin/api/clients -H "Authorization: Bearer $token")"
same "未登入與 Client 的 token 都看不到系統總覽" "401 401" "$(admin_code /admin/api/overview) $(admin_code /admin/api/overview -H "Authorization: Bearer $token")"
csrf=$(admin /admin/api/session | jq -r .csrfToken)
same "登入" 204 "$(admin_code /admin/api/login -d "{\"password\":\"$password\"}")"
csrf=$(admin /admin/api/session | jq -r .csrfToken)
admin /admin/api/clients -d '{"requestId":"a1","name":"每日摘要","auth":"Bearer","access":"ReadOnly"}' > "$work/created"
reader=$(jq -r .token "$work/created") reader_id=$(jq -r .client.id "$work/created")
same "新 Client 可讀取" 200 "$(access "$reader")"
same "名單與匯入結果" "deploy-test:ReadWrite,每日摘要:ReadOnly" "$(admin /admin/api/clients | jq -r '[.items[] | "\(.name):\(.access)"] | join(",")')"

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
admin /admin/api/overview > "$work/overview"
same "總覽列出相同的警告，以及兩天後到期的憑證" BACKUP_COPY_STALE,CERTIFICATE_EXPIRING "$(jq -r '.warnings | join(",")' "$work/overview")"
same "總覽的版本、備份份數與憑證到期日" "$NEXTCUEX_VERSION $(in_volume 'ls /backups/*.db | wc -l' | tr -d ' ') $(date -u -d "$(openssl x509 -in "$work/admin.crt" -noout -enddate | cut -d= -f2)" +%FT%TZ)" \
  "$(jq -r '"\(.version) \(.backup.count) \(.certificateExpiresAtUtc)"' "$work/overview")"
scripts/copy-backups.sh "offsite:$offsite/"
same "再次送達後警告解除" "" "$(api /api/status | jq -r '.warnings | join(",")')"
same "副本內容相同" "$(in_volume "sha256sum < /backups/$name")" "$(sha256sum < "$offsite/$name")"

step "由異機副本還原到獨立環境"
version=$(admin /admin/api/clients | jq --argjson id "$reader_id" '.items[] | select(.id == $id) | .version')
same "在備份之後刪除 Client" 200 "$(admin_code "/admin/api/clients/$reader_id" -X DELETE -d "{\"requestId\":\"a2\",\"expectedVersion\":$version}")"
same "刪除後立即失效" 401 "$(access "$reader")"
original=$(in_volume 'cat /data/nextcuex.db* | sha256sum')
use $RESTORE 5191
scripts/admin.sh restore "$offsite/$name" | tee "$work/restore"
grep -q '待辦 7 筆、歷程 8 筆' "$work/restore" || fail "還原筆數不符"
grep -q '每日摘要　Bearer Token　唯讀　啟用中' "$work/restore" || fail "還原時沒有列出會恢復的 Client"
grep -q '重新撤銷' "$work/restore" || fail "還原時沒有提示核對權限"
compose up -d --wait
same "舊備份會恢復已刪除的 Client" 200 "$(access "$reader")"
same "中文與期限" "更新 NAS 憑證 2026-12-26 週六" "$(api /api/tasks/2 | jq -r '.task | "\(.title) \(.dueDate) \(.dueWeekday)"')"
api /mcp -H 'Accept: application/json, text/event-stream' \
    -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"create_task","arguments":{"title":"還原後由 MCP 新增","requestId":"mcp-1"}}}' > "$work/mcp"
same "還原後由 MCP 新增" "還原後由 MCP 新增" "$(api /api/tasks/8 | jq -r .task.title)"
refuses "已有資料時不還原" "目的地已有資料庫" scripts/admin.sh restore "$offsite/$name"
save_logs
compose down -v
use $MAIN 5190
same "正式副本未改變" "$original" "$(in_volume 'cat /data/nextcuex.db* | sha256sum')"
same "正式環境的撤銷不受影響" 401 "$(access "$reader")"

step "由舊版升級，再以舊映像與升級前備份回退"
git cat-file -e "$OLD_COMMIT" 2>/dev/null || git fetch -q --depth 1 origin "$OLD_COMMIT"
git archive "$OLD_COMMIT" | docker build -q --build-arg VERSION=0.0.0 -t nextcuex:0.0.0 - > /dev/null
printf 'NextCueX__Clients__0__Name=deploy-test\nNextCueX__Clients__0__Token=%s\nNextCueX__Clients__0__Access=ReadWrite\n' "$token" > "$work/env.old"
legacy_ntfy=tk_$(openssl rand -hex 12)
printf 'NextCueX__Ntfy__Url=http://ntfy\nNextCueX__Ntfy__Topic=todo\nNextCueX__Ntfy__Token=%s\n' "$legacy_ntfy" >> "$work/env.old"
echo 'NextCueX__Summary__Weekly=true' >> "$work/env.old"
use $RESTORE 5191
export NEXTCUEX_ENV_FILE="$work/env.old" NEXTCUEX_VERSION=0.0.0
compose up -d --wait --no-build
api /api/tasks -d '{"requestId":"u1","title":"舊版建立"}' >/dev/null
before=$(scripts/admin.sh backup | sed -n 's/^備份完成：//p')
save_logs
export NEXTCUEX_VERSION=0.0.1
compose up -d --wait --no-build
same "升級後沿用原 token 與資料" "0.0.1 舊版建立" "$(api /api/status | jq -r .version) $(api /api/tasks/1 | jq -r .task.title)"
same "升級時另有自動備份" 1 "$(in_volume 'ls /backups/*pre-clients* | wc -l' | tr -d ' ')"
api /api/tasks -d '{"requestId":"u1","title":"舊版建立"}' >/dev/null
same "升級前的請求重送不會重複建立" 1 "$(total)"
api /api/tasks -d '{"requestId":"u2","title":"升級後新增"}' >/dev/null
save_logs
grep -vE '^NextCueX__(Clients|Ntfy)__' "$work/env.old" > "$work/env.migrated" || true
NEXTCUEX_ENV_FILE="$work/env.migrated" compose up -d --wait --no-build
same "移除舊設定並重建後，通知仍可使用" 201 "$(curl -s -o /dev/null -w '%{http_code}' -H "Authorization: Bearer $token" -H 'Content-Type: application/json' \
    http://127.0.0.1:5191/api/reminders -d '{"requestId":"u3","taskId":1,"remindAt":"2099-01-01T08:00:00+08:00"}')"
same "資料庫與備份不含通知 Token 明文" 0 "$(in_volume "cat /data/nextcuex.db* /backups/* | grep -c $legacy_ntfy || true")"
same "金鑰目錄只有服務可存取" "700 1654" "$(in_volume 'stat -c "%a %u" /keys')"
save_logs
compose stop
export NEXTCUEX_VERSION=0.0.0
if compose up -d --wait --no-build 2>/dev/null; then fail "舊映像不應開啟新結構"; fi
compose logs app | grep -q 資料庫來自較新版本 || fail "舊映像失敗的原因不符"
echo "通過：舊映像拒絕開啟新結構"
save_logs
compose stop
scripts/admin.sh restore "$before" --replace
compose up -d --wait --no-build
same "回退後的版本與內容" "0.0.0 1 舊版建立" "$(api /api/status | jq -r .version) $(total) $(api /api/tasks/1 | jq -r .task.title)"
same "升級後新增的內容仍保留在換下的檔案" 1 "$(in_volume 'cat /data/replaced/*/nextcuex.db* | grep -c 升級後新增 | sed "s/[1-9][0-9]*/1/"')"
save_logs
compose down -v
export NEXTCUEX_ENV_FILE="$work/env" NEXTCUEX_VERSION=0.0.1
use $MAIN 5190

step "升級失敗後以舊映像與升級前備份回復"
before=$(scripts/admin.sh backup | sed -n 's/^備份完成：//p')
save_logs
# 模擬新版本在遷移途中弄壞資料庫後結束
printf 'FROM nextcuex:0.0.1\nENTRYPOINT ["sh", "-c", "echo broken > /data/nextcuex.db; exit 1"]\n' | docker build -q -t nextcuex:0.0.2 - >/dev/null
if NEXTCUEX_VERSION=0.0.2 compose up -d --wait --no-build 2>/dev/null; then fail "損壞的版本不應啟動成功"; fi
compose stop
scripts/admin.sh restore "$before" --replace
compose up -d --wait --no-build
same "未指定後台設定檔時後台關閉" 000 "$(admin_code /admin/ 2>/dev/null || true)"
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

step "手機通知"
same "未設定時不可建立提醒" REMINDERS_DISABLED "$(curl -s -H "Authorization: Bearer $token" -H 'Content-Type: application/json' \
    http://127.0.0.1:5190/api/reminders -d '{"requestId":"n0","taskId":2,"remindAt":"2099-01-01T08:00:00+08:00"}' | jq -r .code)"
# 拆分前由主檔啟動的 ntfy，用來驗證改用附加檔後沿用原有資料
git show "$OLD_COMMIT:deploy/compose.yaml" > "$work/compose.old.yaml"
old_ntfy() { docker compose --progress quiet --profile notify -f "$work/compose.old.yaml" "$@"; }
old_ntfy up -d --wait ntfy
old_ntfy exec -T -e NTFY_PASSWORD=before-split ntfy ntfy user add existing 2>/dev/null
cp "$work/env" "$work/env.before"
scripts/setup-notify.sh > "$work/notify" 2>/dev/null
phone=$(sed -n 's/^ *密碼：//p' "$work/notify") ntfy_token=$(sed -n 's/^ *Token：//p' "$work/notify")
same "初始化不修改設定檔" "$(sha256sum < "$work/env.before")" "$(sha256sum < "$work/env")"
same "改用附加檔後沿用既有帳號" existing "$(curl -s -u existing:before-split http://127.0.0.1:5193/v1/account | jq -r .username)"
save_logs
# 刻意不加附加檔，執行中的 ntfy 應不受影響，以下的發送也以此狀態進行
compose_admin up -d --wait
same "漏加附加檔時 ntfy 繼續執行" running "$(docker inspect -f '{{.State.Status}}' $MAIN-ntfy-1)"
csrf=$(admin /admin/api/session | jq -r .csrfToken)
same "重新登入後台" 204 "$(admin_code /admin/api/login -d "{\"password\":\"$password\"}")"
csrf=$(admin /admin/api/session | jq -r .csrfToken)
admin /admin/api/notifications -X PATCH -d "{\"requestId\":\"c1\",\"expectedVersion\":0,\"enabled\":false,\"url\":\"http://ntfy\",\"topic\":\"todo\",\"token\":\"$ntfy_token\"}" > "$work/saved"
same "後台儲存通知設定" "1 false true" "$(jq -r '"\(.version) \(.enabled) \(.hasToken)"' "$work/saved")"
same "唯寫帳號通過連線測試" Succeeded "$(admin /admin/api/notifications/connection-test -d '{"requestId":"c2","expectedVersion":1}' | jq -r .outcome)"
same "停用時仍可傳送測試通知" Succeeded "$(admin /admin/api/notifications/test-message -d '{"requestId":"c3","expectedVersion":1}' | jq -r .outcome)"
same "啟用通知" true "$(admin /admin/api/notifications -X PATCH -d '{"requestId":"c4","expectedVersion":1,"enabled":true}' | jq -r .enabled)"
same "試送模擬摘要" Succeeded "$(admin /admin/api/summaries/test-message -d '{"requestId":"c5","expectedVersion":2,"kind":"Evening"}' | jq -r .outcome)"
# 週報排在三天後，驗收期間不會到期
later_date=$(TZ=Asia/Taipei date -d '+3 days' +%F) later=$(LC_ALL=C date -d "$later_date" +%A)
same "儲存摘要排程" "1 $later" "$(admin /admin/api/summaries -X PATCH -d "{\"requestId\":\"c6\",\"expectedVersion\":0,\"weekly\":{\"enabled\":true,\"days\":[\"$later\"],\"time\":\"21:30\",\"skipEmpty\":true}}" | jq -r '"\(.version) \(.weekly.days[0])"')"
same "預告下一次週報" "$(date -u -d "${later_date}T21:30:00+08:00" +%FT%TZ)" "$(admin /admin/api/summaries/next | jq -r '.items[] | select(.kind == "Weekly") | .nextAtUtc')"
same "總覽的下次摘要與摘要排程相同" "$(admin /admin/api/summaries/next | jq -c .items)" "$(admin /admin/api/overview | jq -c .notifications.summaries)"
ntfy() { curl -s -m 10 "http://127.0.0.1:5193$1" "${@:2}"; }
code() { ntfy "$1" -o /dev/null -w '%{http_code}' "${@:2}"; }
messages() { ntfy '/todo/json?poll=1&since=all' -u "phone:$phone" | jq -r '"\(.title)|\(.message | gsub("\n"; " "))|\(.sequence_id)"'; }
received() { messages | grep -v '|test-' || true; }
# 建立數秒後到期的提醒
remind() { api /api/reminders -d "{\"requestId\":\"$1\",\"taskId\":2,\"remindAt\":\"$(date -u -d "+$2 seconds" +%FT%TZ)\"}" | jq -r .reminder.id; }
state() { api "/api/reminders?taskId=2" | jq -r --argjson id "$1" '.items[] | select(.id == $id) | .status'; }
until_state() { for _ in $(seq "$3"); do [ "$(state "$1")" = "$2" ] && break; sleep 1; done; same "$4" "$2" "$(state "$1")"; }
same "匿名不可訂閱" 403 "$(code '/todo/json?poll=1')"
same "密碼錯誤不可訂閱" 401 "$(code '/todo/json?poll=1' -u phone:wrong)"
same "匿名不可發送" 403 "$(code /todo -d x)"
same "手機帳號不可發送" 403 "$(code /todo -d x -u "phone:$phone")"
same "手機帳號不可讀其他主題" 403 "$(code '/other/json?poll=1' -u "phone:$phone")"
same "手機收到模擬摘要" 1 "$(messages | grep -c '^【測試】晚間回顧')"
same "手機收到測試通知" 1 "$(messages | grep -c 'NextCueX 測試通知|這是由管理後台送出的測試。|test-')"
refuses "重新執行不會默默更換既有憑證" "加上 --rotate" scripts/setup-notify.sh
first=$(remind n1 3)
until_state "$first" Sent 30 "到期後送出"
same "手機收到的內容只有標題" "待辦提醒|更新 NAS 憑證|reminder-$first-v1" "$(received)"
compose_notify stop ntfy
second=$(remind n2 2)
for _ in $(seq 30); do api "/api/reminders?taskId=2" | jq -e '.items[-1].deliveries[0].lastError' >/dev/null && break; sleep 1; done
same "通知服務停止時記為尚未送出" "Pending 無法連線" "$(api "/api/reminders?taskId=2" | jq -r '.items[-1] | "\(.status) \(.deliveries[0].lastError)"')"
same "投遞診斷列出成功與失敗的分類" "Pending Connection,Sent " "$(admin /admin/api/deliveries | jq -r '[.items[] | "\(.status) \(.lastFailure // "")"] | join(",")')"
third=$(remind n3 5)
save_logs
compose stop app
sleep 6
echo 'NextCueX__Summary__Weekly=false' >> "$work/env"
compose_notify up -d --wait
same "重建後以後台的摘要排程為準" 1 "$(compose logs app | grep -c '摘要排程已改由後台管理')"
until_state "$third" Sent 30 "停機期間到期的提醒重啟後補送"
until_state "$second" Sent 90 "通知服務恢復後重試成功"
same "沒有重複通知" "$(printf 'reminder-%s-v1\n' "$first" "$second" "$third")" "$(received | sed 's/.*|//' | sort)"

save_logs
compose_notify exec -T ntfy sh -c 'rm -f /var/lib/ntfy/cache.db*'
compose_notify restart ntfy
for _ in $(seq 30); do [ "$(code /v1/health)" = 200 ] && break; sleep 1; done
same "清空後不留通知標題" "200 " "$(code '/todo/json?poll=1&since=all' -u "phone:$phone") $(messages)"

step "還原通知設定：先隔離核對，再分開復原金鑰"
compose_notify stop ntfy
fourth=$(remind n4 2)
for _ in $(seq 30); do api "/api/reminders?taskId=2" | jq -e '.items[-1].deliveries[0].lastError' >/dev/null && break; sleep 1; done
tar_keys() { compose exec -T app tar -C /keys -cf - .; }
(umask 077; tar_keys > "$work/keys.tar")
pending=$(scripts/admin.sh backup | sed -n 's/^備份完成：//p')
in_volume "cat /backups/$pending" > "$work/pending.db"
state_before=$(state "$fourth")
[ "$state_before" = Pending ] || fail "備份前的提醒應為尚未送出，實際為 $state_before"
use $RESTORE 5191
cp "$work/env" "$work/env.isolated"
cp "$work/env" "$work/env.restored"
echo 'NextCueX__NotificationIsolation=true' >> "$work/env.isolated"
scripts/admin.sh restore "$work/pending.db" > "$work/restore"
grep -q '通知設定：啟用中，目的地 http://ntfy，主題 todo，待送 1 筆' "$work/restore" || fail "還原時沒有列出通知設定"
# 只記錄請求的假 ntfy，用來證明隔離時沒有任何連線
printf '#!/bin/sh\nread -r line; echo "$line" >> /tmp/requests\nprintf "HTTP/1.1 403 Forbidden\\r\\nContent-Length: 0\\r\\nConnection: close\\r\\n\\r\\n"\n' > "$work/fake-ntfy"
chmod 755 "$work/fake-ntfy"
NEXTCUEX_ENV_FILE="$work/env.isolated" compose create
docker run -d --name $FAKE_NTFY --network ${RESTORE}_default --network-alias ntfy -v "$work/fake-ntfy:/fake-ntfy:ro" \
    --entrypoint sh nextcuex:0.0.1 -c 'touch /tmp/requests; exec nc -lk -p 80 -e /fake-ntfy' > /dev/null
requests() { docker exec $FAKE_NTFY sh -c 'wc -l < /tmp/requests' | tr -d ' '; }
NEXTCUEX_ENV_FILE="$work/env.isolated" compose up -d --wait
same "沒有金鑰時可在隔離模式啟動" NOTIFICATION_ISOLATED "$(api /api/status | jq -r '.warnings[] | select(startswith("NOTIFICATION"))')"
attempts() { api "/api/reminders?taskId=2" | jq --argjson id "$fourth" '.items[] | select(.id == $id) | .deliveries[0].attempts'; }
kept=$(attempts)
# 須等到重試時間已過，沒有連線才能證明隔離有效
retry_at=$(api "/api/reminders?taskId=2" | jq --argjson id "$fourth" '.items[] | select(.id == $id) | .deliveries[0].nextAttemptAtUtc | sub("\\.[0-9]+"; "") | fromdate')
while [ "$(date +%s)" -le "$retry_at" ]; do sleep 1; done
sleep 25 # 至少兩輪排程
same "隔離期間沒有任何連線" 0 "$(requests)"
same "隔離期間不消耗待送紀錄" "$kept Pending" "$(attempts) $(state "$fourth")"
save_logs
export NEXTCUEX_ENV_FILE="$work/env.restored"
if compose up -d --wait 2>/dev/null; then fail "缺少金鑰時不應啟動"; fi
compose logs app | grep -q '金鑰遺失' || fail "缺少金鑰的失敗原因不符"
echo "通過：解除隔離但缺少金鑰時拒絕啟動"
save_logs
compose stop
compose run --rm -T --entrypoint tar app -C /keys -xf - < "$work/keys.tar"
compose up -d --wait
for _ in $(seq 90); do [ "$(requests)" -gt 0 ] && break; sleep 1; done
[ "$(requests)" -gt 0 ] || fail "復原金鑰並解除隔離後應恢復送出"
echo "通過：復原金鑰並解除隔離後恢復送出"
save_logs
docker rm -f $FAKE_NTFY > /dev/null
in_volume 'rm -rf /keys/*'
if compose up -d --wait --force-recreate 2>/dev/null; then fail "金鑰遺失後不應啟動"; fi
scripts/admin.sh reset-notifications > "$work/reset" 2>/dev/null
grep -q 已清除通知憑證 "$work/reset" || fail "沒有清除通知憑證"
compose up -d --wait
same "金鑰永久遺失時，清除憑證後恢復啟動，提醒仍保留" "2 1" "$(api /api/tasks/2 | jq -r .task.id) $(api "/api/reminders?taskId=2" | jq --argjson id "$fourth" '[.items[] | select(.id == $id)] | length')"
save_logs
compose down -v
export NEXTCUEX_ENV_FILE="$work/env"
use $MAIN 5190
compose_notify rm -sf ntfy
same "停用後 ntfy 已移除" "" "$(docker ps -aq --filter "name=$MAIN-ntfy")"
# 以必定失敗的 docker 取代，確認會說明原因
printf '#!/bin/sh\necho 模擬失敗 >&2\nexit 1\n' > "$work/docker" && chmod +x "$work/docker"
refuses "通知設定失敗時會說明" "設定未完成" env PATH="$work:$PATH" scripts/setup-notify.sh

step "以 Portainer 設定全新部署並在後台完成首次設定"
use $RESTORE 5191
app=$RESTORE-app-1
stored() { docker run --rm --user 0 -v "$work/storage:/storage" --entrypoint sh nextcuex:0.0.1 -c "$1"; }
# 與指南相同，借用服務容器掛載的資料夾執行管理命令
manage() { docker run --rm -i --volumes-from $app nextcuex:0.0.1 "$@"; }
mkdir "$work/storage"
refuses "資料夾不存在時部署失敗" "does not exist" compose_portainer up -d --wait
same "不會自動建立資料夾" "" "$(ls "$work/storage")"
compose_portainer down
mkdir "$work"/storage/{data,backups,keys}
stored 'chown 0:0 /storage/* && chmod 700 /storage/*'
if compose_portainer up -d --wait 2>/dev/null; then fail "無法寫入資料夾時不應啟動"; fi
docker logs $app 2>&1 | grep -q '無法在 /keys 讀寫' || fail "無法寫入資料夾的失敗原因不符"
echo "通過：資料夾無法寫入時部署失敗"
same "不會自動更改擁有者" "0 0 0" "$(stored 'stat -c %u /storage/* | xargs')"
save_logs
compose_portainer down
stored 'chown 1654:1654 /storage/*'
compose_portainer up -d --wait
same "沒有客戶端時拒絕待辦存取" 401 "$(access "$token")"
rm -f "$work/jar"
docker exec $app cat /keys/admin.pem | sed '/BEGIN PRIVATE KEY/,$d' > "$work/portainer.crt"
cacert="$work/portainer.crt"
setup_code=$(docker logs $app 2>&1 | sed -n 's/.*設定碼 \([A-Z2-9-]\{14\}\).*/\1/p' | tail -1)
[ -n "$setup_code" ] || fail "日誌沒有設定碼"
password2=$(openssl rand -hex 12)
csrf=$(admin /admin/api/session | jq -r .csrfToken)
same "需要首次設定" true "$(admin /admin/api/session | jq .setupRequired)"
same "設定碼錯誤時拒絕" 400 "$(admin_code /admin/api/setup -d "{\"code\":\"AAAA-AAAA-AAAA\",\"password\":\"$password2\"}")"
same "以日誌的設定碼建立管理員" 204 "$(admin_code /admin/api/setup -d "{\"code\":\"$setup_code\",\"password\":\"$password2\"}")"
csrf=$(admin /admin/api/session | jq -r .csrfToken)
first_token=$(admin /admin/api/clients -d '{"requestId":"p1","name":"claude-code","auth":"Bearer","access":"ReadWrite"}' | jq -r .token)
same "建立第一個客戶端後可使用" 200 "$(access "$first_token")"
fingerprint=$(served)
save_logs
compose_portainer up -d --wait --force-recreate
same "重建後沿用資料與憑證" "200 $fingerprint" "$(access "$first_token") $(served)"
same "重建後不再需要設定" false "$(admin /admin/api/session | jq .setupRequired)"
same "重建後不再產生設定碼" 0 "$(docker logs $app 2>&1 | grep -c 設定碼 || true)"

backup=$(docker exec $app dotnet NextCueX.Host.dll backup | sed -n 's/^備份完成：//p')
curl -sS --fail-with-body -o /dev/null -H "Authorization: Bearer $first_token" -H 'Content-Type: application/json' \
    http://127.0.0.1:5191/api/tasks -d '{"requestId":"p2","title":"備份後新增"}'
echo 'NextCueX__NotificationIsolation=true' >> "$work/portainer/stack.env"
save_logs
compose_portainer up -d --wait
isolation() { curl -s -H "Authorization: Bearer $first_token" http://127.0.0.1:5191/api/status | jq -r '.warnings | join(",")'; }
same "還原前已開啟通知隔離" NOTIFICATION_ISOLATED "$(isolation)"
docker stop $app > /dev/null
manage restore "$backup" --replace > "$work/restore"
grep -q 'claude-code　Bearer Token　讀寫　啟用中' "$work/restore" || fail "還原時沒有列出客戶端"
password3=$(openssl rand -hex 12)
printf '%s' "$password3" | manage admin-password - > /dev/null
docker start $app > /dev/null
for _ in $(seq 30); do [ "$(access "$first_token")" = 200 ] && break; sleep 1; done
same "還原後的筆數與隔離狀態" "0 NOTIFICATION_ISOLATED" "$(curl -s -H "Authorization: Bearer $first_token" http://127.0.0.1:5191/api/tasks | jq .total) $(isolation)"
login() { csrf=$(admin /admin/api/session | jq -r .csrfToken); admin_code /admin/api/login -d "{\"password\":\"$1\"}"; }
rm -f "$work/jar"
same "重設後只能以新密碼登入" "400 204" "$(login "$password2") $(login "$password3")"
same "資料夾內的檔案都由服務擁有" 1654 "$(stored 'find /storage/* -exec stat -c %u {} + | sort -u')"
save_logs
compose_portainer down
use $MAIN 5190

step "日誌不含憑證與待辦內容"
save_logs
grep -q 每日備份完成 "$work/logs" || fail "沒有收集到日誌，檢查無效"
[ -n "$ntfy_token" ] && [ -n "$phone" ] || fail "沒有取得通知憑證，檢查無效"
[ -n "$generated_key" ] || fail "沒有取得後台私鑰，檢查無效"
for secret in "$generated_key" "$token" "$reader" "$password" "$ntfy_token" "$legacy_ntfy" "$phone" "$first_token" "$password2" "$password3" 備份後新增 hunter2 "更新憑證" "NAS 憑證" "NAS 登入"; do
    if grep -qF -- "$secret" "$work/logs"; then fail "日誌出現敏感內容"; fi
done
echo "通過：日誌檢查"

printf '\n部署驗收全部通過\n'
