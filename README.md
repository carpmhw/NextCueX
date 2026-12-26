<div align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="brand/svg/dark.svg">
  <img src="brand/svg/light.svg" alt="" width="88" height="88">
</picture>

# NextCueX

**用說的記待辦，資料留在自己的主機。**

自架、單人使用的繁體中文 AI 待辦助理

![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?style=flat-square&logo=dotnet&logoColor=white)
![Docker Compose](https://img.shields.io/badge/Docker-Compose-2496ED?style=flat-square&logo=docker&logoColor=white)
![SQLite](https://img.shields.io/badge/SQLite-003B57?style=flat-square&logo=sqlite&logoColor=white)
![MCP](https://img.shields.io/badge/MCP-Streamable_HTTP-00694A?style=flat-square)
[![MIT](https://img.shields.io/badge/License-MIT-39BA88?style=flat-square)](LICENSE)

[特色](#特色) • [快速開始](#快速開始) • [連接 AI](#連接-ai-客戶端) • [選用功能](#選用功能) • [維運](#維運) • [API](#api) • [開發](#開發)

</div>

NextCueX 讓 Claude Code、ChatGPT 等 AI 客戶端透過 [MCP](https://modelcontextprotocol.io) 管理你的待辦。你只要口述，AI 負責整理成事項、期限與狀態：

> 「週五前要更新 NAS 憑證」<br>
> 「這週有哪些事？」<br>
> 「憑證那件做完了」

服務預設只發布到本機 `127.0.0.1`，遠端連線、手機提醒與手機頁都要自行啟用。

## 特色

- **AI 直接操作**：提供查詢、新增、修改與完成待辦的 MCP 工具，REST API 使用同一份資料。
- **保留原話**：「下個月」這類模糊的時間會照原話記下，不會硬套成日期。
- **不會互相覆蓋**：修改時檢查版本，資料已被別人改過就拒絕寫入。連線中斷後重送也不會重複新增。
- **查得到是誰改的**：每個客戶端各有名稱與權限，異動歷程會記錄來源，也能單獨撤銷。
- **自動備份**：每日備份並檢查完整性，提供還原、升級回復與清除機密的工具。
- **手機可用**：可選擇啟用提醒通知，以及在家中區域網路使用的管理頁。

## 運作方式

```mermaid
flowchart LR
    local["本機 AI 客戶端<br/>Claude Code"] -->|"MCP + token"| app
    remote["遠端 AI 客戶端<br/>ChatGPT"] -->|"MCP"| cf["Cloudflare<br/>Access + Tunnel"] --> app
    phone["手機瀏覽器<br/>（區域網路）"] -->|"REST + token"| app
    app["NextCueX"] --> db[("SQLite<br/>資料與備份")]
    app -->|"到期提醒"| ntfy["ntfy"] --> push["手機通知"]
```

本機連線是基本功能，其餘路徑都是選用。

## 快速開始

需要 Docker Engine 25 以上、Compose v2 與 `openssl`。

1. 下載並啟動服務：

   ```bash
   git clone https://github.com/carpmhw/NextCueX.git && cd NextCueX
   cp deploy/.env.example deploy/.env && chmod 600 deploy/.env
   sed -i "s/^\(NextCueX__Clients__0__Token=\).*/\1$(openssl rand -hex 32)/" deploy/.env
   docker compose -f deploy/compose.yaml up -d --build --wait
   ```

2. 確認可用，會回傳版本與備份狀態：

   ```bash
   TOKEN=$(sed -n 's/^NextCueX__Clients__0__Token=//p' deploy/.env)
   curl -sS -H "Authorization: Bearer $TOKEN" http://127.0.0.1:5180/api/status
   ```

3. 連接 Claude Code，接著就能直接用說的新增待辦：

   ```bash
   claude mcp add --transport http nextcuex http://127.0.0.1:5180/mcp --header "Authorization: Bearer $TOKEN"
   ```

服務位於 `http://127.0.0.1:5180`，主機重新開機後會自動啟動。本文的命令都在儲存庫根目錄執行。

> [!CAUTION]
> 正式環境不可執行 `docker compose down -v`，它會同時刪除資料與備份。該命令只用於名稱以 `nextcuex-test` 開頭的專案。

## 連接 AI 客戶端

MCP 端點為 `http://127.0.0.1:5180/mcp`（Streamable HTTP），使用與 REST 相同的 token。ChatGPT 無法連到本機，請見[遠端連線](#遠端連線)。

| 工具 | 類型 | 用途 |
|---|---|---|
| `get_context` | 讀取 | 現在時間、星期、本週與下週起訖日，以及寫入用的識別碼 |
| `list_tasks` | 讀取 | 搜尋與篩選 |
| `get_task` | 讀取 | 單筆最新內容，可附歷程 |
| `get_summary` | 讀取 | 日或週摘要 |
| `create_task` | 寫入 | 新增 |
| `update_task` | 寫入 | 局部修改 |
| `set_task_status` | 寫入 | 完成、取消、重開 |
| `create_reminder` | 寫入 | 在指定時間通知手機 |
| `list_reminders` | 讀取 | 查詢提醒與投遞結果，並列出尚未設定的提醒原話 |
| `update_reminder` | 寫入 | 改期或取消 |

三個 `reminder` 工具在啟用[手機提醒](#手機提醒選用)後才會出現，已連線的客戶端可能需要重新整理工具清單。唯讀 token 看不到也無法呼叫寫入工具。目前不支援週期事項。

初始化回應的 `serverInfo.icons` 內含淺色與深色的[品牌圖示](brand/README.md)，是否顯示由客戶端決定。

## 選用功能

| 功能 | 用途 | 需要準備 |
|---|---|---|
| [手機提醒](#手機提醒選用) | 在指定時間通知手機，也可開啟早報與週報 | Android 手機、手機連得到的網址 |
| [手機頁](#手機頁選用) | 在家用手機瀏覽與編輯待辦 | 可信任的區域網路 |
| [遠端連線](#遠端連線) | 讓 ChatGPT 等外部客戶端使用 | Cloudflare 網域與 Tunnel |

### 手機提醒（選用）

在指定時間將待辦標題送到手機，使用自架的 [ntfy](https://ntfy.sh)。以下為 Android 的設定，iPhone 的即時通知須經 ntfy.sh 中繼，未包含在內。

<details>
<summary><b>設定步驟、送達規則與停用</b></summary>

#### 1. 啟用

依 ntfy 的位置選擇一種，不要同時使用。

**使用內建的 ntfy**

```bash
scripts/setup-notify.sh                                    # 啟動 ntfy、建立帳號，並寫入 deploy/.env
docker compose -f deploy/compose.yaml up -d --wait
```

腳本會顯示手機登入用的帳號與密碼。手機帳號只能讀取，服務的憑證只能發送，未登入者兩者都不行。重新執行會換掉密碼與憑證。

**使用獨立的 ntfy**

與其他服務共用 ntfy 時，在那個 ntfy 準備兩個帳號：手機帳號對主題 `todo` 只能讀取，服務帳號只能發送，並為服務帳號建立 Token。接著在 `deploy/.env` 填入以下設定，再執行 `docker compose -f deploy/compose.yaml up -d --wait`：

```text
NextCueX__Ntfy__Url=http://<ntfy 主機的區域網路 IP>:5183
NextCueX__Ntfy__Topic=todo
NextCueX__Ntfy__Token=<服務帳號的 Token>
```

ntfy 在同一台主機時也要填區域網路 IP，因為容器內的 `127.0.0.1` 是容器自己。跨主機時 Token 會以明文經過區域網路，請改用 `https`。

> [!WARNING]
> 不要設定 `COMPOSE_PROFILES=notify`，也不要執行 `scripts/setup-notify.sh`。兩者都會啟動內建的 ntfy，腳本還會把連線設定改回內建的。

#### 2. 讓手機連得到

在 Tunnel 新增另一個公開主機名稱，例如 `ntfy.example.com`，服務位址依通道所在位置填寫：

| 通道位置 | 服務位址 |
|---|---|
| 同一台主機，直接執行 | `http://127.0.0.1:5183` |
| 其他主機，或在容器內執行 | `http://<服務主機的區域網路 IP>:5183`，並在 `deploy/.env` 設定 `NEXTCUEX_BIND=0.0.0.0` |

使用獨立的 ntfy 時，監聽位址由那個 ntfy 設定，與 `NEXTCUEX_BIND` 無關。

ntfy App 無法通過 Cloudflare Access 的信箱登入，因此這個網址不要套用信箱政策，由 ntfy 的帳號保護。想多加一層時，可在 Access 建立服務憑證與 **Service Auth** 政策，再於 App 的「設定 → 進階 → 自訂標頭」填入 `CF-Access-Client-Id` 與 `CF-Access-Client-Secret`。

確認未登入無法讀取：

```bash
curl -sS -o /dev/null -w '%{http_code}\n' 'https://ntfy.example.com/todo/json?poll=1'    # 應為 403
```

#### 3. 設定手機

1. 安裝 ntfy App，在設定的使用者管理新增 `https://ntfy.example.com` 與步驟 1 的手機帳號。
2. 訂閱主題 `todo`，勾選使用其他伺服器並填入同一網址。
3. 允許通知，並將 ntfy 排除在電池最佳化之外，否則手機休眠時可能延遲。

#### 早報與週報

預設關閉。在 `deploy/.env` 設定後，執行 `docker compose -f deploy/compose.yaml up -d --wait` 生效：

```text
NextCueX__Summary__Daily=true      # 每日 08:00，當天的摘要
NextCueX__Summary__Weekly=true     # 週日 20:00，下週的摘要
```

時間固定為台北時間。服務停止而錯過時，四小時內會補送，超過就略過。

#### 送達與補送

- 每 10 秒檢查一次到期的提醒，送出失敗時以 1 至 15 分鐘的間隔重試。
- 服務中斷後，24 小時內的提醒會補送並註明原定時間，更早的合併成一則漏送通知。
- 完成或取消待辦時，未送出的提醒自動停用，重開待辦不會恢復。
- 通知預設只含標題，手機離線期間最多保留三天。

| 狀態 | 意義 |
|---|---|
| `Pending` | 等待送出，或送出失敗等待重試 |
| `Sent` | ntfy 已接受，**不代表手機已顯示** |
| `Unknown` | 已送出但沒有收到結果，重試時手機只會更新同一則通知 |
| `Missed` | 超過 24 小時未送出 |
| `Cancelled` | 已取消，或待辦已結束 |

還原備份後，備份當時尚未送出的提醒會依上述規則再次送出。ntfy 的帳號與訊息不在備份內。內建的 ntfy 遺失時重新執行 `scripts/setup-notify.sh` 即可，獨立的 ntfy 要另外備份。

#### 停用

使用內建的 ntfy 時先移除容器，獨立的 ntfy 略過這一步。再從 `deploy/.env` 刪除 `COMPOSE_PROFILES` 與 `NextCueX__Ntfy__`、`NextCueX__Summary__` 開頭的設定，最後套用並刪除 Tunnel 的主機名稱：

```bash
docker compose -f deploy/compose.yaml --profile notify rm -sf ntfy    # 只用於內建的 ntfy
# 編輯 deploy/.env
docker compose -f deploy/compose.yaml up -d --wait
```

</details>

### 手機頁（選用）

在家中區域網路以手機瀏覽、搜尋、新增與編輯待辦，與 AI 使用同一份資料。預設關閉，只在 `NextCueX__AllowedOrigins` 列出的網址提供。

> [!WARNING]
> 區域網路連線使用未加密的 HTTP，token 會以明文傳送，只適合可信任的網路。不要將公開網址加入 `NextCueX__AllowedOrigins`。使用內建的 ntfy 時，`NEXTCUEX_BIND=0.0.0.0` 也會開放它的埠，仍由 ntfy 帳號保護。

<details>
<summary><b>設定步驟與使用方式</b></summary>

#### 1. 啟用

在 `deploy/.env` 設定，`192.168.1.10` 改為服務主機的區域網路 IP。已有相同名稱的設定時直接修改，`NextCueX__AllowedHosts` 須保留原有的網域，客戶端編號接續既有的編號：

```text
NEXTCUEX_BIND=0.0.0.0
NextCueX__AllowedHosts=localhost;127.0.0.1;192.168.1.10
NextCueX__AllowedOrigins=http://192.168.1.10:5180
NextCueX__Clients__1__Name=phone
NextCueX__Clients__1__Token=<執行 openssl rand -hex 10 產生>
NextCueX__Clients__1__Access=ReadWrite
```

這組 token 需要用手機輸入，因此長度較短。請勿與其他客戶端共用，變更紀錄才能分辨是誰修改的。

```bash
docker compose -f deploy/compose.yaml up -d --wait
```

#### 2. 登入

手機連上同一個 Wi-Fi，以瀏覽器開啟 `http://192.168.1.10:5180`，輸入 token。只需輸入一次。可從瀏覽器選單選「加到主畫面」。

#### 3. 使用

- **今天**列出今天到期、進行中與等待中的事，**逾期**、**待回顧**與**收件匣**各有分頁。沒有日期的事在**搜尋**可以找到。
- 點圓圈即完成，可在數秒內復原。點標題可編輯，也可查看變更紀錄。
- 黃底文字表示 AI 或其他客戶端在一天內改過這筆。
- 編輯期間如果有人先改了同一筆，儲存時會列出雙方的差異，不會直接覆蓋。

手機遺失時，移除該組客戶端設定並重建容器即可撤銷。停用手機頁則清空 `NextCueX__AllowedOrigins`。

</details>

### 遠端連線

讓 ChatGPT 等無法連到本機的客戶端使用。Cloudflare Access 負責登入，服務再驗證 Cloudflare 簽發的憑證，並核對應用程式與信箱。需要 Cloudflare 上的網域與已運作的 Tunnel。

> [!IMPORTANT]
> 先以假資料完成下列設定與測試，通過後才指向正式服務。

<details>
<summary><b>設定步驟、撤銷與停用</b></summary>

#### 1. 設定 Cloudflare Access

先建立登入保護，再公開網址。在 Cloudflare 的 **Zero Trust → Access controls → Applications** 新增 **Self-hosted** 應用程式：

1. 公開網域填入要使用的網址，例如 `todo.example.com`，路徑留空。
2. 政策選 **Allow**，條件選 **Emails**，只填自己的信箱。
3. 在進階設定開啟 **Managed OAuth**，允許的重新導向網址填 `https://chatgpt.com/connector/oauth/*`，關閉 localhost 與 loopback 選項。
4. 只有 **Access token lifetime** 設為 15 分鐘。**Grant session duration** 設為 2 週，應用程式與政策的工作階段至少 24 小時，否則 ChatGPT 可能需要頻繁重新登入。
5. 儲存後複製 **Application Audience (AUD) Tag**。

登入憑證無法分辨客戶端，因此每個客戶端須使用各自的網址與應用程式。

#### 2. 以假資料啟動測試環境

複製設定檔為 `deploy/.env.remote-test`，除了 token，另外修改：

```text
COMPOSE_PROJECT_NAME=nextcuex-test-remote
NEXTCUEX_ENV_FILE=.env.remote-test
NEXTCUEX_PORT=5181
```

並填寫檔案末端的遠端連線設定。通道與服務在同一台主機時，不需要 `NEXTCUEX_BIND`。

```bash
docker compose --env-file deploy/.env.remote-test -f deploy/compose.yaml up -d --build --wait
```

設定 `NEXTCUEX_BIND=0.0.0.0` 後，區域網路的裝置也能連到此埠，但仍須登入或 token。通道主機到服務之間是未加密的 HTTP，只適合可信任的區域網路。可另以防火牆限制只有通道主機能連到此埠；Docker 發布的埠不受 `ufw` 一般規則限制，須設定於 `DOCKER-USER` 鏈。

#### 3. 將 Tunnel 指向服務

在既有 Tunnel 新增公開主機名稱，網域與步驟 1 相同，服務填 `http://<服務主機的區域網路 IP>:5181`。以不需驗證的健康檢查確認登入保護已生效：

```bash
curl -sS -o /dev/null -w '%{http_code}\n' https://todo.example.com/health    # 應為 401
```

若為 200，代表請求未經登入就到達服務，請先移除公開主機名稱，再檢查 Access 應用程式的網域。

#### 4. 連接 ChatGPT

在 ChatGPT 網頁版的「外掛程式」新增自訂 MCP 伺服器，網址填 `https://todo.example.com/mcp`，驗證選 **OAuth**，再以步驟 1 的信箱登入。

登入失敗時查看服務日誌。`Cloudflare 登入憑證未通過驗證` 後方為原因，例如 `SecurityTokenInvalidAudienceException` 代表 AUD 填錯，`SecurityTokenSignatureKeyNotFoundException` 代表團隊名稱填錯，或服務無法連到 Cloudflare 取得公鑰。沒有這類日誌而仍被拒絕時，檢查信箱與 `NextCueX__AllowedHosts`。

#### 5. 改用正式服務

在 `deploy/.env` 填入相同的遠端連線設定，執行 `docker compose -f deploy/compose.yaml up -d --wait`，將 Tunnel 的服務位址改為 `5180` 埠，再刪除測試環境：

```bash
docker compose --env-file deploy/.env.remote-test -f deploy/compose.yaml down -v
```

#### 其他客戶端使用 token（選用，未實測）

能自訂標頭的客戶端可沿用具名 token，不必登入。在 Access 建立服務憑證，並於應用程式加上 **Service Auth** 政策，請求附上 `CF-Access-Client-Id`、`CF-Access-Client-Secret` 與原本的 `Authorization: Bearer`。

#### 撤銷與停用

| 目的 | 做法 | 生效時間 |
|---|---|---|
| 撤銷單一客戶端 | 從 `deploy/.env` 移除該組設定，並重建容器 | 立即 |
| 撤銷登入 | 在 Access 撤銷使用者的工作階段或移除政策 | 最長至存取權杖到期 |
| 停用全部遠端連線 | 刪除 Tunnel 的公開主機名稱，並移除 `NEXTCUEX_BIND` 後重建容器。仍要使用手機頁時保留 `NEXTCUEX_BIND` | 立即 |

重建容器使用 `docker compose -f deploy/compose.yaml up -d --wait`。**`restart` 或 `stop` 後再 `start` 不會套用新設定，被撤銷的客戶端仍可存取。**

</details>

## 維運

資料放在 `data` 與 `backups` 兩個資料卷，重建容器不受影響。

### 停止與啟動

```bash
docker compose -f deploy/compose.yaml stop      # 停止，主機重新開機後也不會自動啟動
docker compose -f deploy/compose.yaml start     # 再次啟動
```

停止期間不會備份，重新啟動時若當天尚無備份會自動補做。

### 客戶端與 token

每個客戶端使用各自的名稱與 token，在 `deploy/.env` 以 `NextCueX__Clients__1__Name` 等編號增加，`Access` 可為 `ReadWrite` 或 `ReadOnly`。未設定、重複，或使用保留名稱 `system` 時，服務會拒絕啟動。

更換 token 時保留名稱，歷程仍會歸在同一客戶端。移除該組設定即可單獨撤銷。修改後執行 `docker compose -f deploy/compose.yaml up -d --wait` 生效。

服務只接受允許清單內的 Host 與 Origin，其他請求一律回 403。預設允許本機名稱、不允許任何瀏覽器來源，可用 `NextCueX__AllowedHosts` 與 `NextCueX__AllowedOrigins` 覆寫，多個值以分號分隔。

每個客戶端每分鐘最多 120 次請求，超過時回 429。

### 備份

服務啟動時與每小時檢查一次，當天還沒有備份就自動建立並檢查完整性。保留最近 7 份每日備份，以及更早的 4 份每週備份。手動與匯入前的備份不會自動刪除。

```bash
scripts/admin.sh backup                                            # 立即備份
docker compose -f deploy/compose.yaml exec app ls -l /backups      # 列出備份
docker compose -f deploy/compose.yaml cp app:/backups/<檔名> .     # 取出備份
```

> [!WARNING]
> 備份與資料在同一台主機，硬碟故障時會一起遺失，系統不會提醒這項風險。建議啟用下方的異機備份。

### 異機備份（選用）

另外送一份備份到其他裝置。主機需安裝 `rsync`。目的地可以是 SSH 位置，或已掛載的網路磁碟（NFS、SMB、SSHFS）內的既有目錄：

```bash
scripts/copy-backups.sh 使用者@主機:目錄/
```

確認可執行後以 `crontab -e` 排程。SSH 須使用免密碼的金鑰：

```text
30 3 * * * <儲存庫絕對路徑>/scripts/copy-backups.sh 使用者@主機:目錄/ 2>&1 | logger -t nextcuex-backup
```

首次送達後，服務就會開始監控是否中斷。停用時移除排程，並執行 `docker compose -f deploy/compose.yaml exec app rm /backups/.copied`。

此腳本不刪除目的地的檔案，舊副本請自行清理。備份內容未加密，請限制目的地的存取權限。

### 備份警告

`/api/status` 的 `warnings` 與服務日誌會在下列情況警告：

| 代碼 | 意義 |
|---|---|
| `BACKUP_STALE` | 最近 48 小時沒有成功的備份 |
| `BACKUP_COPY_STALE` | 曾啟用異機備份，但最近 48 小時沒有送達 |
| `NOTIFICATION_FAILING` | 有手機通知連續三次未成功，仍在重試 |

### 還原演練

在獨立的專案還原，不影響正式資料：

```bash
# 準備不含通知設定的設定檔，演練環境才不會把提醒再送到手機
(umask 077; grep -vE '^(COMPOSE_PROFILES|NextCueX__(Ntfy|Summary)__)' deploy/.env > deploy/.env.restore-test)
# 還原並顯示待辦與歷程筆數
COMPOSE_PROJECT_NAME=nextcuex-test-restore scripts/admin.sh restore <備份檔路徑>
# 於 5181 埠核對內容
NEXTCUEX_ENV_FILE=.env.restore-test COMPOSE_PROFILES= NEXTCUEX_PORT=5181 docker compose -p nextcuex-test-restore -f deploy/compose.yaml up -d --wait
# 結束後刪除演練環境，不可省略 -p
docker compose -p nextcuex-test-restore -f deploy/compose.yaml down -v
rm deploy/.env.restore-test
```

啟動時的 `NEXTCUEX_ENV_FILE` 與 `COMPOSE_PROFILES=` 都不可省略，否則還原的提醒可能再次送到手機，或啟動另一個 ntfy。

### 升級

```bash
scripts/admin.sh backup      # 記下檔名，回復時使用
git pull
# 將 deploy/.env 的 NEXTCUEX_VERSION 改為新版本
docker compose -f deploy/compose.yaml up -d --build --wait
```

升級失敗時，用舊映像搭配升級前的備份回復。舊映像在確認新版本穩定前不要刪除。

```bash
docker compose -f deploy/compose.yaml stop
# 將 deploy/.env 的 NEXTCUEX_VERSION 改回舊版本
scripts/admin.sh restore <升級前的備份檔名> --replace
docker compose -f deploy/compose.yaml up -d --wait --no-build
```

`--replace` 會將換下的資料庫移到資料卷的 `/data/replaced/`，不會刪除。升級後才新增的內容不在備份中，可取出該檔案，依「還原演練」查看：

```bash
docker compose -f deploy/compose.yaml exec app ls /data/replaced
docker compose -f deploy/compose.yaml cp app:/data/replaced/<時間>/nextcuex.db .
```

### 由 TODO.md 匯入

```bash
chmod a-w TODO.md                              # 先凍結原檔
scripts/admin.sh import < TODO.md              # 預覽，不寫入
scripts/admin.sh import --commit < TODO.md     # 備份後匯入
```

預覽會列出新增、已存在、衝突與無效的行，只要有衝突或無效就整批不寫入。重複匯入同一份檔案不會產生重複事項。匯入後以服務內的資料為準，不再修改原檔。來源只有建立日期，因此建立時間記為當日零時。

<details>
<summary><b>TODO.md 的格式</b></summary>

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

</details>

### 清除誤存的機密

只能在主機執行，會短暫停止服務：

```bash
scripts/admin.sh purge <編號> [要一併檢查的檔案或目錄…]
```

再次輸入編號後，會永久清除該筆待辦、歷程與請求紀錄並重整資料庫，再列出仍可能含有舊內容的備份與檔案。確認不需要後自行刪除：

```bash
docker compose -f deploy/compose.yaml exec app rm /backups/<檔名>
```

若顯示尚未重整，代表磁碟空間不足等原因使舊內容仍留在檔案中，排除後執行 `scripts/admin.sh compact`。

已啟用手機提醒時，ntfy 最多保留三天的通知標題，可清空後重新啟動。手機上的通知須自行刪除。使用獨立的 ntfy 時改在它的部署目錄執行，會一併清除其他服務的訊息：

```bash
docker compose -f deploy/compose.yaml exec ntfy sh -c 'rm -f /var/lib/ntfy/cache.db*'
docker compose -f deploy/compose.yaml restart ntfy
```

清除無法撤回已外洩的內容，密碼或憑證請立即更換。

## API

除了 `/health`，所有路徑都需要 `Authorization: Bearer <token>`。

| 路徑 | 方法 | 用途 |
|---|---|---|
| `/api/tasks` | GET | 查詢，可用 `q`、`project`、`status`（可重複）、`dueFrom`、`dueTo`、`page`、`pageSize` |
| `/api/tasks` | POST | 新增 |
| `/api/tasks/{id}` | GET、PATCH | 讀取、局部修改 |
| `/api/tasks/{id}/status` | POST | 變更狀態、完成、取消、重開 |
| `/api/tasks/{id}/events` | GET | 異動歷程與來源客戶端 |
| `/api/changes` | GET | 一天內異動過的待辦，各列出最後一次的來源客戶端 |
| `/api/summary` | GET | 摘要，可用 `date` 與 `range=day` 或 `week` |
| `/api/reminders` | GET | 查詢提醒，可用 `taskId`、`status`（可重複）、`from`、`to`、`page`、`pageSize` |
| `/api/reminders` | POST | 新增提醒 |
| `/api/reminders/{id}` | PATCH | 改期或取消提醒 |
| `/api/deliveries` | GET | 最近 100 筆投遞紀錄，包含早報、週報與漏送通知，可用 `status`、`from`、`to` |
| `/api/status` | GET | 版本、最近備份時間與警告 |

- 每次寫入都要有新的 `requestId`。連線中斷時以相同 `requestId` 與內容重送，會得到原結果而不會重複寫入。
- 修改時附上最後讀到的 `version` 作為 `expectedVersion`。回 409 `VERSION_CONFLICT` 時，重新讀取後再決定是否修改。
- `dueDate` 是日期，`dueAt` 是含時差的精確時間，兩者擇一。清除欄位使用 `clearFields`，不可傳 `null`。
- `dateHint` 與 `remindHint` 保留「下個月」等原話，並各自以 `dateHintRecordedOn`、`remindHintRecordedOn` 記錄說話當天的日期，未提供時由服務填入。
- 值為空的欄位不會出現在回應中。
- 寫入回應的 `warnings` 含 `DUE_IN_PAST` 時，表示已寫入但期限早於現在。
- 錯誤格式為 `{"code":"…","message":"…"}`。

<details>
<summary><b>呼叫範例</b></summary>

`TOKEN` 的取得方式見[快速開始](#快速開始)。

```bash
api() { curl -sS -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' "$@"; echo; }

api http://127.0.0.1:5180/api/tasks -d '{"requestId":"demo-1","title":"更新 NAS 憑證","dueDate":"2026-12-26"}'
api -X PATCH http://127.0.0.1:5180/api/tasks/1 -d '{"requestId":"demo-2","expectedVersion":1,"patch":{"priority":"High"},"clearFields":["due"]}'
api http://127.0.0.1:5180/api/tasks/1/status -d '{"requestId":"demo-3","expectedVersion":2,"status":"Done"}'
api -G http://127.0.0.1:5180/api/tasks --data-urlencode 'q=憑證'
api 'http://127.0.0.1:5180/api/summary?range=week'
# 以下需要先啟用手機提醒，taskId 改為未完成的待辦編號
api http://127.0.0.1:5180/api/reminders -d '{"requestId":"demo-4","taskId":2,"remindAt":"2026-12-25T08:00:00+08:00"}'
api -X PATCH http://127.0.0.1:5180/api/reminders/1 -d '{"requestId":"demo-5","expectedVersion":1,"cancel":true}'
```

</details>

## 開發

以 .NET 10、ASP.NET Core 與 EF Core（SQLite）建置，手機頁為不需建置工具的靜態檔案。

| 路徑 | 內容 |
|---|---|
| `src/NextCueX.Core` | 待辦與提醒的規則 |
| `src/NextCueX.Infrastructure` | 資料庫、備份、匯入與通知送出 |
| `src/NextCueX.Host` | REST、MCP、驗證與手機頁 |
| `tests/NextCueX.Tests` | 單元、整合、MCP 合約與瀏覽器測試 |
| `deploy`、`scripts` | 容器設定與管理腳本 |
| `evals` | AI 對話評測腳本 |

需要 .NET SDK 10.0.100 以上。測試使用 Playwright 的 Chromium，首次執行前先安裝。

```bash
dotnet restore --locked-mode
dotnet build --configuration Release --no-restore
playwright=tests/NextCueX.Tests/bin/Release/net10.0/.playwright
$playwright/node/linux-x64/node $playwright/package/cli.js install --with-deps chromium
dotnet test --configuration Release --no-build
scripts/deploy-test.sh      # 以假資料驗證容器部署、匯入、還原、回復、清除與手機通知，約 3 分鐘，需要 jq
```

不使用容器啟動：

```bash
export NextCueX__DatabasePath=/tmp/nextcuex/nextcuex.db
export NextCueX__Clients__0__Name=dev
export NextCueX__Clients__0__Token="$(openssl rand -hex 32)"
export NextCueX__Clients__0__Access=ReadWrite
dotnet run --project src/NextCueX.Host --configuration Release --no-build
```

token 也可改用 secret 檔，以 `NextCueX__Clients__0__TokenFile` 指定路徑並移除 `Token`。備份預設放在資料庫旁的 `backups` 目錄，可用 `NextCueX__BackupPath` 指定。

PR 會執行建置與測試，目標為 `main` 的 PR 另外執行部署驗收。

### 新增資料庫遷移

```bash
dotnet tool restore
dotnet ef migrations add <名稱> --project src/NextCueX.Infrastructure --startup-project src/NextCueX.Host
```

### 對話評測

以 Claude Code 對假資料執行 B01–B14 與補充案例，提醒送往模擬的 ntfy，每段對話各用獨立的服務與資料庫。會使用你的 Claude 帳號額度。

```bash
dotnet build --configuration Release
python3 evals/run.py --runs 5 --out evals/runs/<名稱>.jsonl
```

ChatGPT 等只能手動操作的遠端客戶端改用 `evals/remote.py`，用法見檔案開頭說明。

更換模型、工具說明或伺服器說明後須重跑。自動判定之外，仍要閱讀對話紀錄確認語意。
