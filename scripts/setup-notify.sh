#!/usr/bin/env bash
# 啟動 ntfy、建立帳號與主題權限，並將連線設定寫入 deploy/.env。重新執行會換掉密碼與憑證。
#   scripts/setup-notify.sh
# 測試環境以 NEXTCUEX_ENV_FILE 指定設定檔，相對路徑以 deploy 目錄為準。
set -Eeuo pipefail
cd "$(dirname "$0")/../deploy"

env_file=${NEXTCUEX_ENV_FILE:-.env}
[ -w "$env_file" ] || { echo "找不到可寫入的設定檔：$env_file" >&2; exit 1; }
export COMPOSE_PROFILES=notify
topic=todo

log=$(mktemp)
trap 'cat "$log" >&2; echo "設定未完成，設定檔沒有變更。若先前已啟用，通知可能因此中斷，排除問題後請重新執行。" >&2' ERR
trap 'rm -f "$log"' EXIT

compose() { docker compose -f compose.yaml "$@"; }
# 密碼經環境變數傳入，不會出現在容器的程序清單。訊息只在失敗時顯示。
ntfy() { NTFY_PASSWORD=${password:-} compose exec -T -e NTFY_PASSWORD ntfy ntfy "$@" 2> "$log"; }

compose up -d --wait ntfy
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

# 先寫完整的新檔再換上，磁碟已滿等情況才不會弄丟既有的 token。mktemp 建立的檔案只有擁有者可讀寫。
new=$(mktemp "$env_file.XXXXXX")
trap 'rm -f "$log" "$new"' EXIT
{
    grep -vE '^(COMPOSE_PROFILES|NextCueX__Ntfy__(Url|Topic|Token))=' "$env_file"
    printf 'COMPOSE_PROFILES=notify\nNextCueX__Ntfy__Url=http://ntfy\nNextCueX__Ntfy__Topic=%s\nNextCueX__Ntfy__Token=%s\n' $topic "$token"
} > "$new"
mv "$new" "$env_file"

cat <<EOF
已寫入設定，執行 docker compose -f deploy/compose.yaml up -d --wait 後生效。
手機 ntfy App 請訂閱主題 $topic，並以下列帳號登入。密碼只顯示這一次：
  使用者：phone
  密碼：$phone_password
EOF
