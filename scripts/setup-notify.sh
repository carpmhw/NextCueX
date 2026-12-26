#!/usr/bin/env bash
# 啟動內建的 ntfy、建立帳號與主題權限，並顯示要在後台「通知設定」填寫的內容。
#   scripts/setup-notify.sh             首次設定。帳號已存在時不變更，避免使用中的憑證默默失效
#   scripts/setup-notify.sh --rotate    更換手機密碼與發送 Token，舊的立即失效，須到後台換上新的 Token
# 測試環境以 NEXTCUEX_ENV_FILE 指定設定檔，相對路徑以 deploy 目錄為準。
set -Eeuo pipefail
cd "$(dirname "$0")/../deploy"

case "${1:-}" in '' | --rotate) ;; *) echo "用法：scripts/setup-notify.sh [--rotate]" >&2; exit 2 ;; esac
env_file=${NEXTCUEX_ENV_FILE:-.env}
[ -w "$env_file" ] || { echo "找不到可寫入的設定檔：$env_file" >&2; exit 1; }
export COMPOSE_PROFILES=notify
topic=todo

log=$(mktemp)
trap 'cat "$log" >&2; echo "設定未完成，設定檔沒有變更。若先前已啟用，通知可能因此中斷，排除問題後請以 --rotate 重新執行。" >&2' ERR
trap 'rm -f "$log"' EXIT

compose() { docker compose -f compose.yaml "$@"; }
# 密碼經環境變數傳入，不會出現在容器的程序清單。訊息只在失敗時顯示。
ntfy() { NTFY_PASSWORD=${password:-} compose exec -T -e NTFY_PASSWORD ntfy ntfy "$@" 2> "$log"; }

compose up -d --wait ntfy
compose exec -T ntfy ntfy user list > "$log" 2>&1
if [ "${1:-}" != --rotate ] && grep -q '^user nextcuex ' "$log"; then
    echo "內建的 ntfy 已有帳號，沒有變更。遺失密碼或 Token 時請加上 --rotate，舊的會立即失效。" >&2
    exit 1
fi

# 手機只能讀取，服務只能發送，兩者都不能存取其他主題。
for account in phone:read-only nextcuex:write-only; do
    user=${account%%:*} password=$(openssl rand -hex 12)
    ntfy user remove "$user" > /dev/null || true # 首次執行時帳號尚不存在
    ntfy user add "$user" > /dev/null
    ntfy access "$user" $topic "${account#*:}" > /dev/null
    if [ "$user" = phone ]; then phone_password=$password; fi
done
compose exec -T ntfy ntfy token add nextcuex > "$log" 2>&1
token=$(grep -oE 'tk_[a-z0-9]+' "$log" | head -n 1)
: > "$log"

# 只記下要一起啟動內建的 ntfy，連線設定由後台保存。先寫完整的新檔再換上，磁碟已滿等情況才不會弄丟既有內容。
new=$(mktemp "$env_file.XXXXXX")
trap 'rm -f "$log" "$new"' EXIT
{
    grep -v '^COMPOSE_PROFILES=' "$env_file"
    printf 'COMPOSE_PROFILES=notify\n'
} > "$new"
mv "$new" "$env_file"

cat <<EOT
內建的 ntfy 已啟動。以下的 Token 與密碼只顯示這一次。

請在後台的「通知設定」填入並儲存，測試成功後啟用通知：
  網址：http://ntfy
  Topic：$topic
  Token：$token

手機 ntfy App 請訂閱主題 $topic，並以下列帳號登入：
  使用者：phone
  密碼：$phone_password
EOT
