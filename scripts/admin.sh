#!/usr/bin/env bash
# 主機管理命令。預設操作正式專案 nextcuex，以 COMPOSE_PROJECT_NAME 指定其他專案。
#   scripts/admin.sh backup
#   scripts/admin.sh import [--commit] < TODO.md
#   scripts/admin.sh restore <備份檔路徑或備份卷內的檔名> [--replace]
#   scripts/admin.sh purge <編號> [要一併檢查的檔案或目錄…]
#   scripts/admin.sh compact
set -euo pipefail

compose() { docker compose -f "$(dirname "$0")/../deploy/compose.yaml" "$@"; }

run=(run --rm)
[ -t 0 ] || run+=(-T)

# 還原、清除與重整須獨占資料庫。只有原本在執行的服務才會在結束後重新啟動。
if [[ "${1:-}" =~ ^(restore|purge|compact)$ ]] && [ -n "$(compose ps -q --status running --status restarting app)" ]; then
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
    *)
        compose "${run[@]}" app "${@:-help}"
        ;;
esac
