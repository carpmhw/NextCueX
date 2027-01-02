# 維運

以下命令在儲存庫根目錄執行。一般啟停與重建見 [README](../README.md#維運)；Portainer 請用 [Stack 維運命令](portainer.md#維運)。範例中的 `<…>` 請連同括號換成實際值。

## 客戶端與 token

- 每個客戶端各有名稱、憑證與唯讀或讀寫權限，資料庫只保存 token 的雜湊。變更在**下一次請求**生效，token 到期也是。期限與輪替見[後台](admin.md#token-的期限與輪替)。
- `deploy/.env` 的 `NextCueX__Clients__*` 只匯入一次，之後修改不會生效。確認可用後請刪除，避免留存 token 明文。
- 任一組設定無效、重複，或使用保留名稱 `system` 時，整批不寫入並拒絕啟動。也可用 `scripts/admin.sh import-clients` 單獨匯入。
- 允許清單以外的 Host 與 Origin 一律回 403，可用 `NextCueX__AllowedHosts` 與 `NextCueX__AllowedOrigins` 設定，多個值以分號分隔。
- 每個客戶端的 REST 與 MCP 合計每分鐘最多 120 次，超過回 429。

## 備份

每天自動備份並檢查完整性，保留最近 7 份每日備份與更早的 4 份每週備份。手動與升級、匯入前的備份不會自動刪除。

```bash
scripts/admin.sh backup                                            # 立即備份
docker compose -f deploy/compose.yaml exec app ls -l /backups      # 列出備份
read -rp '備份檔名：' backup
docker compose -f deploy/compose.yaml cp "app:/backups/$backup" ./backup.db
```

> [!WARNING]
> `backup.db` 含私人資料，請存放於受保護的目錄，勿覆寫既有備份。另存異機副本以防硬碟故障。

## 異機備份

主機需安裝 `rsync`。目的地可用 SSH 或已掛載的網路磁碟目錄。先手動確認，再用 `crontab -e` 排程；SSH 須能以金鑰免互動登入：

```bash
scripts/copy-backups.sh 使用者@主機:目錄/
# 排程：30 3 * * * <儲存庫絕對路徑>/scripts/copy-backups.sh 使用者@主機:目錄/ 2>&1 | logger -t nextcuex-backup
```

備份內容未加密，請限制目的地的存取權限，舊副本須自行清理。停用時移除排程，並執行 `docker compose -f deploy/compose.yaml exec app rm /backups/.copied`。

## 狀態警告

`/api/status` 的 `warnings` 會在下列情況警告，啟用後台時也可在[總覽](admin.md#6-查看系統狀態)查看。備份的兩項另會寫入服務日誌：

| 代碼 | 意義 |
|---|---|
| `BACKUP_STALE` | 最近 48 小時沒有成功的備份 |
| `BACKUP_COPY_STALE` | 曾啟用異機備份，但最近 48 小時沒有送達 |
| `NOTIFICATION_FAILING` | 有手機通知至少三次未確認成功，仍在重試。正在送出的不計入，成功或不再重試後解除。可在後台的[投遞診斷](admin.md#5-追查手機通知)查看原因 |
| `NOTIFICATION_ISOLATED` | 通知隔離已開啟，不會送出任何通知 |

## 還原演練

使用獨立專案、空資料卷與主機上的備份檔。先把備份從正式卷取出，以下以 `./backup.db` 為例。若備份有啟用中的 Cloudflare 客戶端，須保留團隊網域。

```bash
(umask 077; grep -E '^(NEXTCUEX_VERSION|NextCueX__CloudflareTeam)=' deploy/.env > deploy/.env.restore-test)
cat >> deploy/.env.restore-test <<'EOF'
NEXTCUEX_ENV_FILE=.env.restore-test
NEXTCUEX_BIND=127.0.0.1
NEXTCUEX_PORT=5181
NextCueX__NotificationIsolation=true
EOF
COMPOSE_PROJECT_NAME=nextcuex-test-restore NEXTCUEX_ENV_FILE=.env.restore-test scripts/admin.sh restore ./backup.db
drill=(docker compose -p nextcuex-test-restore --env-file deploy/.env.restore-test -f deploy/compose.yaml)
"${drill[@]}" up -d --wait
"${drill[@]}" logs app | grep '通知隔離已開啟'
```

核對還原筆數及 `http://127.0.0.1:5181/api/status` 的 `NOTIFICATION_ISOLATED`。備份已含通知目的地，**不可只移除環境設定**，也不要匯入正式金鑰或啟動內建 ntfy。完成後在同一個 Bash 終端機清理：

```bash
"${drill[@]}" down -v
rm deploy/.env.restore-test
```

## 還原

> [!WARNING]
> 還原會回復客戶端、管理密碼、通知設定與操作紀錄。備份後才撤銷的權限與 token **可能再次有效**。

還原正式環境時，先停用 Tunnel 等外部入口，再依序：

1. 在 `deploy/.env` 加入 `NextCueX__NotificationIsolation=true`。
2. 執行 `scripts/admin.sh restore <備份檔路徑> --replace`，核對列出的客戶端、通知目的地與待送數量。還原後服務會維持停止。

   備份來自 0.8.0 或更早的版本，且 `deploy/.env` 已沒有 `NextCueX__Ntfy__*` 時，請一併移除 `NextCueX__Summary__*`，否則解除隔離後會拒絕啟動。在後台重新設定通知後，到「摘要排程」開啟。
3. 如需重設密碼，依[管理員帳號](admin.md#管理員帳號)操作。
4. 重建容器，沒有使用後台時省略 `-f deploy/compose.admin.yaml`。**不可使用 `start`**，它不會套用步驟 1 的設定，提醒可能立即送出：

   ```bash
   docker compose -f deploy/compose.yaml -f deploy/compose.admin.yaml up -d --wait
   ```

   確認 `/api/status` 的 `warnings` 有 `NOTIFICATION_ISOLATED`，再到後台重新撤銷不應恢復的權限。
5. 逐頁查詢 `/api/reminders?status=Pending&status=Unknown`，用[REST API](api.md#呼叫範例)取消已處理的提醒。隔離期間仍可查詢、取消，不能新增或改期。
6. 換到其他主機時，匯入對應的[通知金鑰](notifications.md#通知金鑰)。
7. 移除 `NextCueX__NotificationIsolation`，再執行一次步驟 4 的命令，並在後台確認目的地、「摘要排程」與測試。憑證在備份之後換過時，請換上目前的內容。
8. 確認無誤後才恢復外部入口。

`--replace` 會將換下的資料庫移到 `/data/replaced/`，不會刪除，可取出後依[還原演練](#還原演練)查看：

```bash
docker compose -f deploy/compose.yaml exec app ls /data/replaced
read -rp '時間目錄：' stamp
docker compose -f deploy/compose.yaml cp "app:/data/replaced/$stamp/nextcuex.db" .
```

## 升級

先讀下方舊版注意事項。保留舊映像及權限為 `600` 的 `deploy/.env` 副本。以下以 Bash 示範，升級與回退共用同一組 Compose 檔：

```bash
dc=(docker compose -f deploy/compose.yaml)
# 已啟用後台或內建 ntfy 時，分別取消對應行的註解
# dc+=(-f deploy/compose.admin.yaml)
# dc+=(-f deploy/compose.notify.yaml)
scripts/admin.sh backup      # 記下檔名
git pull
# 將 deploy/.env 的 NEXTCUEX_VERSION 更新為新版範例的版本
"${dc[@]}" up -d --build --wait
```

### 使用內建 ntfy 的既有部署

若原本用 `COMPOSE_PROFILES=notify`，升級時改加 `-f deploy/compose.notify.yaml`，重建後刪除 `COMPOSE_PROFILES`。沿用原帳號、Token 與訊息，不必再跑設定腳本。獨立 ntfy 不加此檔。

### 由 0.8.0 或更早的版本升級

由下列版本升級時，部分設定會從 `deploy/.env` 移到資料庫，可在同一次升級完成：

| 原版本 | 移入資料庫的設定 | 繼續保留的設定 |
|---|---|---|
| 0.8.0 或更早 | `NextCueX__Ntfy__*` | `NextCueX__Summary__*` |
| 0.7.1 或更早 | 另有 `NextCueX__Clients__*` | `NextCueX__CloudflareTeam` |

1. 保留原設定再升級。服務會先備份再匯入一次，設定有誤時拒絕啟動。
2. 確認各客戶端可用；有通知設定時，在後台測試連線並匯出[通知金鑰](notifications.md#通知金鑰)。`NextCueX__Summary__*` 在後台儲存過「摘要排程」之後才可移除。
3. 刪除已移入的設定，重建容器後再確認一次。

升級時沒有 `NextCueX__Ntfy__*` 會視為停用通知，之後須由後台設定。

### 升級失敗時的回退

資料庫結構變更後，舊版可能無法開啟。先停用外部入口，換回升級前的 `deploy/.env`、映像與備份。沿用上方 `dc`，並確認 Compose 檔與舊版相容：

```bash
"${dc[@]}" stop app
# 換回原設定，確認 NEXTCUEX_VERSION 為舊版
read -rp '升級前的備份檔名：' backup
scripts/admin.sh restore "$backup" --replace
```

確認還原成功後再啟動：

- 0.9.0 起：依[還原](#還原)開啟通知隔離，以 `"${dc[@]}" up -d --wait --no-build` 啟動並核對權限與提醒。
- 0.8.0 或更早：不支援通知隔離或透過 Cloudflare Access 發送。先移除 `NextCueX__Ntfy__*` 與 `NextCueX__Summary__*` 停用通知，核對權限後以 `"${dc[@]}" up -d --wait --no-build` 啟動。
- 回到 0.11.1 或更早的版本時，舊版不會檢查 Token 的期限，備份之後才到期、停用、重設或刪除的 Token 可能再次有效。開放外部入口前，先在後台停用或重設不應恢復的客戶端。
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

## 容量評估

用假資料估算長期使用後的速度、記憶體與容量，**在開發主機執行，不會連到正式服務**。需先[安裝 Chromium](../README.md#開發)，比較基準時另需 `jq`：

```bash
scripts/benchmark-growth.sh                                          # 三組規模，約 25 分鐘，大多在等待限流額度
scripts/benchmark-growth.sh --size small                             # 只跑一組，約 8 分鐘
scripts/benchmark-growth.sh --baseline artifacts/benchmarks/<檔名>.json   # 與先前的報告比較
```

| 規模 | 待辦 | 歷程 | 投遞 |
|---|---:|---:|---:|
| `small` | 1,000 | 1,000 | 1,000 |
| `medium` | 10,000 | 10,000 | 10,000 |
| `large` | 10,000 | 100,000 | 100,000 |

- `medium` 與 `large` 的待辦內容相同，差別只在歷程與投遞。請求紀錄隨寫入次數增加，實際筆數列在報告。
- 資料由 `--seed` 決定，預設固定。評估期間請勿執行其他高負載工作，也不要啟停 Docker 容器，網路變動會使瀏覽器斷線（`ERR_NETWORK_CHANGED`）而失敗。
- 報告寫入 `artifacts/benchmarks/`，不含待辦內容、憑證與主機名稱。檔名帶 `-incomplete` 或退出碼不為 0 代表結果無效，不可作為基準。

**判讀**

- p50 是一般情況，p95 是較慢的情況，各取 30 次。手機項目由觸發算到清單與提醒都更新，其餘是單次請求，兩者不可互相比較。
- 硬體、執行環境、瀏覽器、種子、資料或量測方法不同時，報告只列出差異，不比較數值。
- 單次變慢不代表退步。請在同一台主機重跑三輪，三輪都超出基準範圍且方向一致時，才檢查查詢計畫與多餘的請求。
- 手機頁同時送出多個請求時，會因更新最近存取時間而互相等待，每次約 150 毫秒，因此 p50 與 p95 可能跳動。這與資料量無關，比較時請一併看最小值。
- 業務時間固定，因此不含正式服務每秒一次的最近存取寫入。
- 報告列出量測前後的主機負載，明顯偏高時請重跑。
- 記憶體包含測試框架，不等於正式容器的用量。未完成的事項占 35%，遠多於一般使用，用來找出瓶頸，不代表日常速度。
- 請求紀錄用來避免重複寫入，至少保留 30 天。報告只提供容量依據，不會清除任何資料。

## 清除誤存的機密

只能在主機執行，會短暫停止服務：

```bash
read -rp '待辦編號：' id
scripts/admin.sh purge "$id"   # 可在編號後加上要檢查的檔案或目錄
```

再次輸入編號後，會永久清除該筆待辦、歷程與請求紀錄，並列出仍可能含有舊內容的備份與檔案，確認不需要後自行刪除：

```bash
read -rp '確認要刪除的備份檔名：' backup
docker compose -f deploy/compose.yaml exec app rm "/backups/$backup"
```

若顯示尚未重整，代表磁碟空間不足等原因使舊內容仍留在檔案中，排除後執行 `scripts/admin.sh compact`。

手機上的通知須自行刪除。共用 ntfy 請洽管理員，清空快取會影響其他服務。以下**僅限內建 ntfy**，會清除全部快取訊息：

```bash
notify=(docker compose -f deploy/compose.yaml -f deploy/compose.notify.yaml)
"${notify[@]}" stop ntfy
"${notify[@]}" run --rm --no-deps --entrypoint /bin/sh ntfy -c 'rm -f /var/lib/ntfy/cache.db*'
"${notify[@]}" start ntfy
```

清除無法撤回已外洩的內容，密碼或憑證請立即更換。
