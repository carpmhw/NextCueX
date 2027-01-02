# Portainer 部署

適用於 Docker Standalone（Engine 25+）。Stack 內含後台，主機免下載儲存庫；建立資料夾與部分維運需用主機命令列。

## 1. 準備映像

在儲存庫根目錄建置。將 `registry.example.com` 換成主機可用的 Registry，版本與 [`deploy/.env.example`](../deploy/.env.example) 的 `NEXTCUEX_VERSION` 一致：

```bash
version=0.12.0
image=registry.example.com/nextcuex:$version
docker build --build-arg VERSION="$version" -t "$image" .
docker push "$image"
```

Registry 需要登入時，先在 Portainer 的 **Registries** 加入。每個版本使用不同的標籤，不要覆蓋舊的，回退時會用到。

## 2. 準備資料夾

在主機執行，`/srv/nextcuex` 可換成其他絕對路徑。容器以 UID 1654 執行，不會自動建立資料夾或調整權限：

```bash
sudo mkdir -p /srv/nextcuex/{data,backups,keys}
sudo chown 1654:1654 /srv/nextcuex/{data,backups,keys}
sudo chmod 700 /srv/nextcuex/{data,backups,keys}
```

| 資料夾 | 內容 |
|---|---|
| `data` | 資料庫。須放在本機磁碟，不要使用 NFS 或 SMB |
| `backups` | 每日備份 |
| `keys` | 通知憑證的金鑰與後台憑證，不包含在備份中 |

## 3. 建立 Stack

1. 選擇 **Stacks → Add stack**，名稱填 `nextcuex`。後面的命令以這個名稱為準。
2. 選擇 **Web editor**，貼上 [`deploy/portainer/compose.yaml`](../deploy/portainer/compose.yaml) 的完整內容。
3. 在 **Environment variables** 切換到 **Advanced mode**，貼上並改成你的內容，`192.168.1.10` 為服務主機的區域網路 IP：

   ```text
   NEXTCUEX_IMAGE=registry.example.com/nextcuex:0.12.0
   NEXTCUEX_STORAGE=/srv/nextcuex
   NEXTCUEX_ADMIN_HOST=192.168.1.10
   NEXTCUEX_ADMIN_BIND=192.168.1.10
   NEXTCUEX_ADMIN_SOURCES=192.168.1.0/24
   ```

4. 按下 **Deploy the stack**。

5180 預設只限本機。跨主機連線須設定 `NEXTCUEX_BIND` 與 `NextCueX__AllowedHosts`，詳見[手機頁與遠端連線](mobile-remote.md)。此 Stack 使用自簽憑證，未掛載 `NEXTCUEX_ADMIN_CERTIFICATE` 或 `NEXTCUEX_ADMIN_KEY`。

## 4. 首次設定

1. 在 **Containers** 開啟 `nextcuex-app-1` 的 **Logs**，找到後台憑證的 SHA-256 指紋與設定碼。
2. 以內網的裝置開啟 `https://192.168.1.10:5182/admin`，在瀏覽器的警告頁確認指紋相同再繼續。
3. 輸入設定碼與新密碼，建立管理員後會直接登入。
4. 新增第一個客戶端。選 Bearer Token 時立即保存 token，需修改待辦時選「讀寫」。

設定碼只能使用一次，每次重新啟動都會更換，請在部署後立即完成。後台的操作與疑難排解見[後台](admin.md)。

手機提醒需搭配[獨立的 ntfy](notifications.md#使用獨立的-ntfy)。用 CueEchoes 或 Portainer Console 建立帳號，再到後台填入發送 Token 並測試。

> [!WARNING]
> 已經使用過的服務不應該再出現設定頁。出現時代表掛載到錯誤的資料夾，請先停止容器並核對 `NEXTCUEX_STORAGE`，不要繼續設定。

### 無法啟動

| 訊息 | 處理方式 |
|---|---|
| `bind source path does not exist` | 資料夾不存在，核對 `NEXTCUEX_STORAGE` 與步驟 2 |
| `無法在 /keys 讀寫後台憑證` | `keys` 的擁有者有誤，重新執行步驟 2 的 `chown` |
| `unable to open database file` | `data` 的擁有者有誤，重新執行步驟 2 的 `chown` |
| `每日備份失敗` | 服務可以使用，但 `backups` 的擁有者有誤 |

## 維運

> [!IMPORTANT]
> 在 **Containers** 停止 `nextcuex-app-1`。**Stop this stack** 會移除容器，導致 `--volumes-from` 無法使用；重新啟動 Stack 即可恢復。

修改環境變數後，按 **Update the stack** 重建容器才會生效，只重新啟動容器不會套用。

在主機執行維運命令前，先取得目前映像（更新後須重取）：

```bash
image=$(docker inspect -f '{{.Config.Image}}' nextcuex-app-1)
```

### 備份

每天自動備份到 `backups` 資料夾。立即備份：

```bash
docker exec nextcuex-app-1 dotnet NextCueX.Host.dll backup
```

請定期將 `backups` 複製到其他裝置。`keys` 須另外保存，第一次儲存通知設定與更換憑證後各匯出一次：

```bash
(umask 077; docker exec nextcuex-app-1 tar -C /keys -cf - . > nextcuex-keys.tar)
```

### 還原

> [!WARNING]
> 還原後，備份之後才撤銷的權限與 token 會**再次有效**，尚未送出的提醒也可能重送。請先閱讀[還原](operations.md#還原)的說明，並停用 Tunnel 等外部入口。

1. 加入環境變數 `NextCueX__NotificationIsolation=true` 並更新 Stack，確認日誌出現「通知隔離已開啟」。
2. 輸入 `backups` 內的備份檔名。異機備份請先放入該目錄，將擁有者改為 1654：

   ```bash
   read -rp '備份檔名：' backup
   docker stop nextcuex-app-1 &&
     docker run --rm --volumes-from nextcuex-app-1 "$image" restore "$backup" --replace &&
     docker start nextcuex-app-1
   ```

3. 確認 `/api/status` 有 `NOTIFICATION_ISOLATED`，核對還原命令列出的通知目的地。在後台重新撤銷權限，用 [REST API](api.md#呼叫範例) 取消已處理的提醒。
4. 換到新的主機時，匯入先前保存的金鑰：

   ```bash
   docker exec -i nextcuex-app-1 tar -C /keys -xf - < nextcuex-keys.tar
   ```

5. 移除 `NextCueX__NotificationIsolation` 並更新 Stack。確認通知設定與權限後再恢復外部入口。

### 升級與回退

1. 立即備份，並記下檔名。
2. 將 `NEXTCUEX_IMAGE` 改為新版本並更新 Stack。版本說明提到 `deploy/portainer/compose.yaml` 有變更時，一併更新編輯器的內容。

資料庫結構變更後，舊版可能無法開啟。回退時依[還原](#還原)停用外部入口並隔離通知，用**舊映像**還原升級前的備份：

```bash
read -rp '舊映像完整名稱與標籤：' old_image
read -rp '升級前的備份檔名：' backup
docker stop nextcuex-app-1 &&
  docker run --rm --volumes-from nextcuex-app-1 "$old_image" restore "$backup" --replace
```

成功後將 `NEXTCUEX_IMAGE` 改回舊版，保持隔離並更新 Stack，接續還原步驟 3 至 5。

### 忘記管理密碼

```bash
docker stop nextcuex-app-1
read -rsp '新密碼：' p; printf '%s' "$p" | docker run --rm -i --volumes-from nextcuex-app-1 "$image" admin-password -; unset p
docker start nextcuex-app-1
```

所有登入會隨之失效。

### 其他管理命令

金鑰無法找回時，可停機清除通知憑證。待辦與提醒會保留，重啟後須在後台重填憑證：

```bash
docker stop nextcuex-app-1
docker run --rm --volumes-from nextcuex-app-1 "$image" reset-notifications
docker start nextcuex-app-1
```

`--volumes-from` 只沿用掛載，不會帶入 Stack 環境變數或主機檔案。不可直接照搬 `scripts/admin.sh` 的參數。
