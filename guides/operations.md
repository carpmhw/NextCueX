# 維運

命令都在儲存庫根目錄執行。以 Portainer 部署時沒有儲存庫，請改用 [Portainer 部署](portainer.md#維運)的命令。

停止、啟動與重建容器的命令見 [README](../README.md#維運)。使用後台時，`docker compose … up` 都要加上 `-f deploy/compose.admin.yaml`；使用內建的 ntfy 時，再加上 `-f deploy/compose.notify.yaml`。

## 客戶端與 token

- 每個客戶端各有名稱、憑證與唯讀或讀寫權限，資料庫只保存 token 的雜湊。變更在**下一次請求**生效。
- `deploy/.env` 的 `NextCueX__Clients__*` 只匯入一次，之後修改不會生效。確認可用後請刪除，避免留存 token 明文。
- 任一組設定無效、重複，或使用保留名稱 `system` 時，整批不寫入並拒絕啟動。也可用 `scripts/admin.sh import-clients` 單獨匯入。
- 允許清單以外的 Host 與 Origin 一律回 403，可用 `NextCueX__AllowedHosts` 與 `NextCueX__AllowedOrigins` 設定，多個值以分號分隔。
- 每個客戶端每分鐘最多 120 次請求，超過時回 429。

## 備份

每天自動備份並檢查完整性，保留最近 7 份每日備份與更早的 4 份每週備份。手動與升級、匯入前的備份不會自動刪除。

```bash
scripts/admin.sh backup                                            # 立即備份
docker compose -f deploy/compose.yaml exec app ls -l /backups      # 列出備份
docker compose -f deploy/compose.yaml cp app:/backups/<檔名> .     # 取出備份
```

> [!WARNING]
> 備份與資料在同一台主機，硬碟故障時會一起遺失，系統不會提醒這項風險。建議啟用下方的異機備份。

## 異機備份

另外送一份備份到其他裝置，主機需安裝 `rsync`。目的地可以是 SSH 位置，或已掛載的網路磁碟內的既有目錄。確認可執行後以 `crontab -e` 排程，SSH 須使用免密碼的金鑰：

```bash
scripts/copy-backups.sh 使用者@主機:目錄/
# 排程：30 3 * * * <儲存庫絕對路徑>/scripts/copy-backups.sh 使用者@主機:目錄/ 2>&1 | logger -t nextcuex-backup
```

備份內容未加密，請限制目的地的存取權限，舊副本須自行清理。停用時移除排程，並執行 `docker compose -f deploy/compose.yaml exec app rm /backups/.copied`。

## 狀態警告

`/api/status` 的 `warnings` 與服務日誌會在下列情況警告：

| 代碼 | 意義 |
|---|---|
| `BACKUP_STALE` | 最近 48 小時沒有成功的備份 |
| `BACKUP_COPY_STALE` | 曾啟用異機備份，但最近 48 小時沒有送達 |
| `NOTIFICATION_FAILING` | 有手機通知連續三次未成功，仍在重試 |
| `NOTIFICATION_ISOLATED` | 通知隔離已開啟，不會送出任何通知 |

## 還原演練

在獨立的專案還原，不影響正式資料：

```bash
# 準備開啟通知隔離的設定檔，演練環境才不會把提醒再送到手機
(umask 077; grep -vE '^NextCueX__(Ntfy__|Summary__|NotificationIsolation)' deploy/.env > deploy/.env.restore-test)
echo 'NextCueX__NotificationIsolation=true' >> deploy/.env.restore-test
# 還原並顯示待辦與歷程筆數
COMPOSE_PROJECT_NAME=nextcuex-test-restore scripts/admin.sh restore <備份檔路徑>
# 於 5181 埠核對內容
NEXTCUEX_ENV_FILE=.env.restore-test NEXTCUEX_PORT=5181 docker compose -p nextcuex-test-restore -f deploy/compose.yaml up -d --wait
# 結束後刪除演練環境，不可省略 -p
docker compose -p nextcuex-test-restore -f deploy/compose.yaml down -v
rm deploy/.env.restore-test
```

`NEXTCUEX_ENV_FILE` 不可省略，也不要指定 `deploy/compose.notify.yaml`。備份包含通知的目的地，因此**一定要開啟通知隔離**，只移除環境設定不能阻止送出。演練不需要正式的金鑰，也不要匯入。

## 還原

> [!WARNING]
> 備份包含客戶端、管理員、通知設定與操作紀錄。備份之後才停用、刪除或重設的權限與 token，還原後會**再次有效**，管理密碼與通知目的地也會回到當時的內容。

還原正式環境時，先停用 Tunnel 等外部入口，再依序：

1. 在 `deploy/.env` 加入 `NextCueX__NotificationIsolation=true`。
2. 執行 `scripts/admin.sh restore <備份檔路徑> --replace`，核對列出的客戶端、通知目的地與待送數量。還原後服務會維持停止。

   備份來自 0.8.0 或更早的版本，且 `deploy/.env` 已沒有 `NextCueX__Ntfy__*` 時，請一併移除 `NextCueX__Summary__*`，否則解除隔離後會拒絕啟動。在後台重新設定通知後再加回。
3. 需要時執行 `scripts/admin.sh admin-password` 重設管理密碼。
4. 重建容器，沒有使用後台時省略 `-f deploy/compose.admin.yaml`。**不可使用 `start`**，它不會套用步驟 1 的設定，提醒可能立即送出：

   ```bash
   docker compose -f deploy/compose.yaml -f deploy/compose.admin.yaml up -d --wait
   ```

   確認 `/api/status` 的 `warnings` 有 `NOTIFICATION_ISOLATED` 才繼續，再於後台重新停用、刪除或重設備份之後撤銷過的客戶端。
5. 以 `/api/reminders?status=Pending&status=Unknown` 核對待送的提醒，取消已經處理過的。
6. 換到其他主機時，匯入對應的[通知金鑰](notifications.md#通知金鑰)。
7. 移除 `NextCueX__NotificationIsolation`，再執行一次步驟 4 的命令，並在後台確認目的地與測試。憑證在備份之後換過時，請換上目前的內容。
8. 確認無誤後才恢復外部入口。

`--replace` 會將換下的資料庫移到 `/data/replaced/`，不會刪除，可取出後依[還原演練](#還原演練)查看：

```bash
docker compose -f deploy/compose.yaml exec app ls /data/replaced
docker compose -f deploy/compose.yaml cp app:/data/replaced/<時間>/nextcuex.db .
```

## 升級

```bash
scripts/admin.sh backup      # 記下檔名，回復時使用
git pull
# 將 deploy/.env 的 NEXTCUEX_VERSION 改為新版本
docker compose -f deploy/compose.yaml up -d --build --wait
```

使用後台時，啟動命令要加上 `-f deploy/compose.admin.yaml`。確認新版本穩定前，不要刪除舊映像。

### 使用內建 ntfy 的既有部署

0.9.0 與更早的版本由 `deploy/.env` 的 `COMPOSE_PROFILES=notify` 啟動內建的 ntfy，現在改為指定 `deploy/compose.notify.yaml`。更新儲存庫後，依[手機提醒](notifications.md#1-準備-ntfy)的命令重建一次，再刪除 `COMPOSE_PROFILES`。既有的帳號、Token 與訊息都會沿用。使用獨立的 ntfy 時不需要調整。

### 由 0.8.0 或更早的版本升級

由下列版本升級時，部分設定會從 `deploy/.env` 移到資料庫，可在同一次升級完成：

| 原版本 | 移入資料庫的設定 | 繼續保留的設定 |
|---|---|---|
| 0.8.0 或更早 | `NextCueX__Ntfy__*` | `NextCueX__Summary__*` |
| 0.7.1 或更早 | 另有 `NextCueX__Clients__*` | `NextCueX__CloudflareTeam` |

1. 升級前另外保留一份 `deploy/.env`，權限設為 `600`，回退時會用到。
2. 保留要移入的設定並升級。服務會先自動備份再移入一次，原本的 token、權限、通知目的地與啟用狀態都不變。設定有誤時拒絕啟動，可在日誌看到原因。
3. 確認各客戶端可用，並在後台的**通知設定**測試連線。
4. 刪除已移入的設定並重建容器，再確認一次。
5. 匯出[通知金鑰](notifications.md#通知金鑰)。

升級時沒有 `NextCueX__Ntfy__*` 會視為停用通知，之後須由後台設定。

### 升級失敗時的回退

舊版本無法開啟升級後的資料庫，必須將映像與備份一起換回：

```bash
docker compose -f deploy/compose.yaml stop
# 將 deploy/.env 的 NEXTCUEX_VERSION 改回舊版本
scripts/admin.sh restore <升級前的備份檔名> --replace
docker compose -f deploy/compose.yaml up -d --wait --no-build
```

回到 0.8.0 或更早的版本時，還要換回升級前的 `deploy/.env`，並在啟動前核對：

- 舊版本不支援以 Cloudflare Access 發送，也不支援通知隔離。請確認 `NextCueX__Ntfy__*` 仍可使用，或先移除以停用通知。
- 回到 0.7.1 或更早的版本時，先移除升級後已撤銷的客戶端，否則會再次有效。

## 由 TODO.md 匯入

```bash
chmod a-w TODO.md                              # 先凍結原檔
scripts/admin.sh import < TODO.md              # 預覽，不寫入
scripts/admin.sh import --commit < TODO.md     # 備份後匯入
```

預覽會列出新增、已存在、衝突與無效的行，有衝突或無效就整批不寫入。重複匯入不會產生重複事項。匯入後以服務內的資料為準。

### TODO.md 的格式

一行一筆，備註寫在下方的縮排引言，可有多行。`#` 開頭的標題與空白行會略過：

```markdown
- [ ] 標題 | id=MD-001 | status=Todo | due=2026-12-26 | priority=Normal | created=2026-12-22
  > 備註
```

| 欄位 | 規則 |
|---|---|
| `id` | 必填，不可重複 |
| `status` | 必填。`Inbox`、`Todo`、`InProgress`、`Waiting`、`Someday`、`Done`、`Cancelled` |
| `created` | 必填，建立日期 |
| `due` | 只有日期的期限 |
| `dueAt` | 有時刻的期限，須含時差，例如 `2026-12-23T09:00+08:00`。不可與 `due` 並存 |
| `priority` | `Low`、`Normal`、`High`，省略時為 `Normal` |
| `project` | 專案名稱 |
| `hint` | 模糊時間的原話，例如「下個月」 |
| `remind` | 提醒要求的原話，例如「明早八點」。匯入後不會自動建立提醒 |
| `hintOn` | 說出 `hint` 或 `remind` 的日期，有原話時必填 |
| `review` | 回顧日 |
| `completed` | 完成時間，須含時差 |

- 沒有值的欄位整個省略。標題中的直線寫成 `\|`。
- 只有 `Done` 使用 `[x]`，且必須有 `completed`。其他狀態都用 `[ ]`。
- `Someday` 不可有期限。

## 清除誤存的機密

只能在主機執行，會短暫停止服務：

```bash
scripts/admin.sh purge <編號> [要一併檢查的檔案或目錄…]
```

再次輸入編號後，會永久清除該筆待辦、歷程與請求紀錄，並列出仍可能含有舊內容的備份與檔案，確認不需要後自行刪除：

```bash
docker compose -f deploy/compose.yaml exec app rm /backups/<檔名>
```

若顯示尚未重整，代表磁碟空間不足等原因使舊內容仍留在檔案中，排除後執行 `scripts/admin.sh compact`。

已啟用手機提醒時，另外清空 ntfy 保留的通知標題，手機上的通知須自行刪除。使用獨立的 ntfy 時改在它的部署目錄執行，會一併清除其他服務的訊息：

```bash
docker compose -f deploy/compose.yaml -f deploy/compose.notify.yaml exec ntfy sh -c 'rm -f /var/lib/ntfy/cache.db*'
docker compose -f deploy/compose.yaml -f deploy/compose.notify.yaml restart ntfy
```

清除無法撤回已外洩的內容，密碼或憑證請立即更換。
