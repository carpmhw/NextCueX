# Portainer 部署

在 Portainer 的網頁編輯器建立服務，主機不需要儲存庫與管理腳本。後台會一併啟用，管理員與客戶端都在瀏覽器建立。

適用於 Docker Standalone（Docker Engine 25 以上）。資料存放在你指定的主機資料夾，準備資料夾與部分維運操作需要主機的命令列。

## 1. 準備映像

專案沒有公開的映像。在有儲存庫的電腦建置，再推送到主機連得到的 Registry：

```bash
docker build --build-arg VERSION=0.11.0 -t <Registry>/nextcuex:0.11.0 .
docker push <Registry>/nextcuex:0.11.0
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
   NEXTCUEX_IMAGE=<Registry>/nextcuex:0.11.0
   NEXTCUEX_STORAGE=/srv/nextcuex
   NEXTCUEX_ADMIN_HOST=192.168.1.10
   NEXTCUEX_ADMIN_BIND=192.168.1.10
   NEXTCUEX_ADMIN_SOURCES=192.168.1.0/24
   ```

4. 按下 **Deploy the stack**。

待辦的 5180 埠預設只有主機本身能連線。其他裝置或另一台主機上的 Tunnel 要連線時，加入 `NEXTCUEX_BIND=0.0.0.0`。其他選用設定與 [`deploy/.env.example`](../deploy/.env.example) 相同，也填在這裡，例如[手機頁](mobile-remote.md#手機頁)的 `NextCueX__AllowedOrigins`。

## 4. 首次設定

1. 在 **Containers** 開啟 `nextcuex-app-1` 的 **Logs**，找到後台憑證的 SHA-256 指紋與設定碼。
2. 以內網的裝置開啟 `https://192.168.1.10:5182/admin`，在瀏覽器的警告頁確認指紋相同再繼續。
3. 輸入設定碼與新密碼，建立管理員後會直接登入。
4. 新增第一個客戶端並保存 token。

設定碼只能使用一次，每次重新啟動都會更換，請在部署後立即完成。後台的操作與疑難排解見[後台](admin.md)。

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
> 要停止服務時，在 **Containers** 停止 `nextcuex-app-1`。不要使用 **Stop this stack**，它會移除容器，下方借用容器設定的命令就無法執行。資料夾不受影響，重新啟動 Stack 即可恢復。

修改環境變數後，按 **Update the stack** 重建容器才會生效，只重新啟動容器不會套用。

下方的命令在主機執行，先設定映像名稱：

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
2. 停止服務並還原，`<備份檔名>` 為 `backups` 資料夾內的檔名。由其他裝置取回的備份先放進該資料夾，並將擁有者改為 1654：

   ```bash
   docker stop nextcuex-app-1
   docker run --rm --volumes-from nextcuex-app-1 "$image" restore <備份檔名> --replace
   docker start nextcuex-app-1
   ```

3. 核對命令列出的客戶端與通知目的地，在後台重新撤銷不應恢復的權限，並取消已經處理過的提醒。
4. 換到新的主機時，匯入先前保存的金鑰：

   ```bash
   docker exec -i nextcuex-app-1 tar -C /keys -xf - < nextcuex-keys.tar
   ```

5. 刪除 `NextCueX__NotificationIsolation` 並更新 Stack，再恢復外部入口。

### 升級與回退

1. 立即備份，並記下檔名。
2. 將 `NEXTCUEX_IMAGE` 改為新版本並更新 Stack。版本說明提到 `deploy/portainer/compose.yaml` 有變更時，一併更新編輯器的內容。

舊版本無法開啟升級後的資料庫。回退時先以**舊版本**的映像還原升級前的備份，再將 `NEXTCUEX_IMAGE` 改回舊版本並更新 Stack：

```bash
docker stop nextcuex-app-1
docker run --rm --volumes-from nextcuex-app-1 <Registry>/nextcuex:<舊版本> restore <備份檔名> --replace
```

### 忘記管理密碼

```bash
docker stop nextcuex-app-1
read -rsp '新密碼：' p; printf '%s' "$p" | docker run --rm -i --volumes-from nextcuex-app-1 "$image" admin-password -; unset p
docker start nextcuex-app-1
```

所有登入會隨之失效。

### 其他管理命令

其他指南中的 `scripts/admin.sh <命令>`，在這裡改為先停止容器，再執行 `docker run --rm -i --volumes-from nextcuex-app-1 "$image" <命令>`，例如金鑰無法找回時的 `reset-notifications`。完成後以 `docker start nextcuex-app-1` 恢復服務。
