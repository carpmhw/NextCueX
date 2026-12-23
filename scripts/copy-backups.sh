#!/usr/bin/env bash
# 將備份複製到另一台裝置，成功後更新服務記錄的送達時間。適合由主機排程每日執行。
#   scripts/copy-backups.sh 使用者@主機:目錄/     經 SSH
#   scripts/copy-backups.sh /mnt/nas/nextcuex/    已掛載的網路磁碟
# 不刪除目的地的檔案，避免本機資料遺失時連副本一起清掉。
set -euo pipefail

destination=${1:?用法：scripts/copy-backups.sh <目的地>}
compose() { docker compose -f "$(dirname "$0")/../deploy/compose.yaml" "$@"; }

# 網路磁碟未掛載時，副本會寫到本機而不自知，因此只接受已掛載的網路檔案系統。
if [[ "$destination" != *:* ]]; then
    type=$(findmnt -n -o FSTYPE -T "$destination" || true)
    if [ ! -d "$destination" ] || [[ ! "$type" =~ ^(nfs|cifs|smb|fuse\.) ]]; then
        echo "$destination 不存在或不在網路磁碟上，請確認已掛載。" >&2
        exit 1
    fi
fi

staging=$(mktemp -d)
trap 'rm -rf "$staging"' EXIT
compose cp app:/backups/. "$staging" >/dev/null
if ! compgen -G "$staging/nextcuex-*.db" >/dev/null; then
    echo "沒有可複製的備份。" >&2
    exit 1
fi
rsync -rt --chmod=D700,F600 --include='nextcuex-*.db' --exclude='*' "$staging/" "$destination"
compose exec -T app touch /backups/.copied
echo "已複製到 $destination"
