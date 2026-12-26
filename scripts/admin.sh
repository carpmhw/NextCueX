#!/usr/bin/env bash
# 主機管理命令。預設操作正式專案 nextcuex，以 COMPOSE_PROJECT_NAME 指定其他專案。
#   scripts/admin.sh backup
#   scripts/admin.sh import [--commit] < TODO.md
#   scripts/admin.sh restore <備份檔路徑或備份卷內的檔名> [--replace]
#   scripts/admin.sh purge <編號> [要一併檢查的檔案或目錄…]
#   scripts/admin.sh compact
#   scripts/admin.sh import-clients             將 deploy/.env 的 Client 一次性匯入資料庫
#   scripts/admin.sh admin-init <密碼檔>        建立後台管理員
#   scripts/admin.sh admin-password <密碼檔>    忘記密碼時重設
set -euo pipefail

compose() { docker compose -f "$(dirname "$0")/../deploy/compose.yaml" "$@"; }

run=(run --rm)
[ -t 0 ] || run+=(-T)

# 還原、清除、重整、匯入 Client 與變更管理員須獨占資料庫。只有原本在執行的服務才會在結束後重新啟動。
if [[ "${1:-}" =~ ^(restore|purge|compact|import-clients|admin-init|admin-password)$ ]] && [ -n "$(compose ps -q --status running --status restarting app)" ]; then
    trap 'compose start app' EXIT
    compose stop app
fi

case "${1:-}" in
    restore)
        if [ -f "${2:-}" ]; then
            compose run --rm -T app restore - "${@:3}" < "$2"
        else
            compose "${run[@]}" app "$@"
        fi
        ;;
    purge)
        # 唯讀掛載要檢查的路徑，並借用目前使用者的群組權限讀取。無法讀取的檔案會列為待確認。
        mounts=() inside=()
        for path in "${@:3}"; do
            path=$(realpath -e "$path")
            mounts+=(-v "$path:/host$path:ro")
            inside+=("/host$path")
        done
        compose "${run[@]}" --user "1654:$(id -g)" "${mounts[@]}" app purge "${2:-}" "${inside[@]}"
        ;;
    admin-init | admin-password)
        # 密碼由標準輸入傳入，不出現在命令紀錄與程序清單，容器也不需要讀取主機檔案的權限。
        file=${2:?請指定密碼檔}
        [ -f "$file" ] || { echo "找不到密碼檔：$file" >&2; exit 1; }
        [[ "$(stat -c %a "$file")" =~ 00$ ]] || { echo "密碼檔的權限過寬，請先執行 chmod 600 $file" >&2; exit 1; }
        compose run --rm -T app "$1" - < "$file"
        ;;
    *)
        compose "${run[@]}" app "${@:-help}"
        ;;
esac
