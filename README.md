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

服務預設只發布到本機 `127.0.0.1`，後台、遠端連線、手機提醒與手機頁都要自行啟用。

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
    admin["管理員瀏覽器<br/>（內網）"] -->|"HTTPS + 帳密"| app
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

`deploy/.env` 的客戶端只在第一次啟動時匯入，之後要新增或調整請啟用[後台](#後台選用)。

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
| [後台](#後台選用) | 新增客戶端、調整權限、撤銷憑證、設定手機通知與查閱操作紀錄 | 可信任的內網、HTTPS 憑證 |
| [手機提醒](#手機提醒選用) | 在指定時間通知手機，也可開啟早報與週報 | 後台、Android 手機、手機連得到的網址 |
| [手機頁](#手機頁選用) | 在家用手機瀏覽與編輯待辦 | 可信任的區域網路 |
| [遠端連線](#遠端連線) | 讓 ChatGPT 等外部客戶端使用 | Cloudflare 網域與 Tunnel |

### 後台（選用）

在內網以瀏覽器管理客戶端與手機通知：新增、調整權限、停用、重設 token、設定 Cloudflare 登入、切換 ntfy，並查閱操作紀錄。第一次啟動後，客戶端與通知設定只能由後台變更。

後台使用獨立的 HTTPS 埠，同時檢查網域與來源位址，預設關閉。原本的 `5180` 埠沒有後台。

> [!WARNING]
> 不要將 Tunnel 或反向代理指向後台的埠。後台不提供外網使用，經轉送的請求會被拒絕。

<details>
<summary><b>設定步驟、使用方式與停用</b></summary>

#### 1. 準備憑證

憑證須包含開啟後台時使用的網域或 IP。已有內網憑證時可直接使用，沒有時可自行簽發，瀏覽器會要求確認一次。`192.168.1.10` 改為服務主機的區域網路 IP：

```bash
mkdir -p deploy/certs
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 825 \
  -keyout deploy/certs/admin.key -out deploy/certs/admin.crt \
  -subj '/CN=NextCueX' -addext 'subjectAltName=IP:192.168.1.10'
sudo chown 1654 deploy/certs/admin.key && sudo chmod 400 deploy/certs/admin.key    # 容器以 UID 1654 執行
```

更換憑證後須重新啟動服務。

#### 2. 啟用

在 `deploy/.env` 加入：

```text
NEXTCUEX_ADMIN_HOST=192.168.1.10
NEXTCUEX_ADMIN_BIND=192.168.1.10
NEXTCUEX_ADMIN_SOURCES=192.168.1.0/24
NEXTCUEX_ADMIN_CERTIFICATE=./certs/admin.crt
NEXTCUEX_ADMIN_KEY=./certs/admin.key
```

依[管理員帳號](#管理員帳號)建立管理員，再啟動服務：

```bash
docker compose -f deploy/compose.yaml -f deploy/compose.admin.yaml up -d --wait
```

啟用後，本文其他 `docker compose … up` 命令也要加上 `-f deploy/compose.admin.yaml`。忘記時後台會關閉，待辦不受影響，重新執行上面的命令即可恢復。

設定有誤時服務會拒絕啟動，並在日誌指出是哪一項。

#### 3. 核對來源

以內網的裝置開啟 `https://192.168.1.10:5182/admin`，應出現登入頁。回應 `SOURCE_NOT_ALLOWED` 時查看日誌中的來源位址：

```bash
docker compose -f deploy/compose.yaml logs app | grep 拒絕後台連線
```

在服務主機本身開啟時，來源會是 Docker 的閘道位址。如果**其他裝置**的來源也都顯示為閘道位址（例如 rootless Docker 或 Docker Desktop），代表無法分辨來源，請不要啟用後台，也不要為此放寬允許的來源。

#### 4. 管理客戶端

以帳號 `admin` 登入。閒置 30 分鐘、服務重新啟動或修改密碼後須重新登入。密碼每分鐘最多嘗試 5 次。

| 頁面 | 用途 |
|---|---|
| 總覽 | 客戶端數量、最近存取與最近操作 |
| Client 管理 | 搜尋、新增、編輯、停用、重設 token 與刪除 |
| 通知設定 | ntfy 的網址、Topic、憑證與啟停，並可測試，見[手機提醒](#手機提醒選用)。憑證儲存後不會再顯示 |
| 操作紀錄 | 登入、每次異動與通知測試的時間、對象及結果，不含密碼、token、AUD 與信箱 |
| 帳號設定 | 修改密碼，成功後所有裝置都會登出 |

- **新增**：驗證方式可選 Bearer Token 或 Cloudflare Access，建立後不可更改。新客戶端預設為唯讀。
- **Token 只顯示一次**，關閉後無法再查看。遺失時請重設，舊的會立即失效。
- **停用**可隨時恢復並沿用原本的憑證，**刪除**無法復原。
- 顯示「連不到服務，結果尚未確認」時，直接再按一次即可，不會重複執行。

#### 停用

以不含 `compose.admin.yaml` 的命令重建容器，再刪除 `deploy/.env` 的 `NEXTCUEX_ADMIN_` 設定。客戶端維持原有權限：

```bash
docker compose -f deploy/compose.yaml up -d --wait
```

</details>

### 手機提醒（選用）

在指定時間將待辦標題送到手機，使用自架的 [ntfy](https://ntfy.sh)。以下為 Android 的設定，iPhone 的即時通知須經 ntfy.sh 中繼，未包含在內。

<details>
<summary><b>設定步驟、送達規則與停用</b></summary>

#### 1. 準備 ntfy

連線設定都在[後台](#後台選用)填寫，請先啟用後台。再依 ntfy 的位置選擇一種，不要同時使用。

**使用內建的 ntfy**

```bash
scripts/setup-notify.sh      # 啟動 ntfy、建立帳號，並顯示要填入後台的網址、Topic 與 Token
```

手機帳號只能讀取，服務的 Token 只能發送，未登入者兩者都不行。Token 與密碼只顯示一次，遺失時執行 `scripts/setup-notify.sh --rotate` 更換，舊的立即失效，須到後台換上新的 Token。

**使用獨立的 ntfy**

與其他服務共用 ntfy 時，在那個 ntfy 準備兩個帳號：手機帳號對主題 `todo` 只能讀取，服務帳號只能發送，並為服務帳號建立 Token。

ntfy 在同一台主機時，網址也要填區域網路 IP，例如 `http://192.168.1.10:5183`，因為容器內的 `127.0.0.1` 是容器自己。

> [!WARNING]
> 不要設定 `COMPOSE_PROFILES=notify`，也不要執行 `scripts/setup-notify.sh`，兩者都會啟動內建的 ntfy。

#### 2. 在後台設定與測試

在後台開啟**通知設定**：

1. 填入網址、Topic 與 Token，先不勾選「啟用通知」，按**儲存設定**。
2. 按**測試連線**。這一步只核對伺服器與帳號，不會發布訊息。
3. 按**傳送測試通知**並確認，會實際發布一則固定內容的通知。
4. 勾選**啟用通知**後再次儲存，立即生效，不需重新啟動服務。已連線的 AI 客戶端可能要重新整理工具清單，才會看到提醒工具。

| 測試結果 | 意義 |
|---|---|
| 測試連線成功 | 帳號有效。**不代表**可以發送到這個 Topic |
| ntfy 已接受測試通知 | 可以發送。**不代表手機已收到** |
| 驗證或授權遭拒 | 憑證錯誤，或帳號沒有發送權限。無法分辨是 Cloudflare Access 還是 ntfy 拒絕，兩邊都要核對 |
| 被要求轉址 | 可能被帶到登入頁，請核對網址與 Access 政策 |
| 結果未知 | 逾時或回應無法判讀，通知**可能已經送出**，請先查看手機 |

- 測試只使用已儲存的設定，通知停用時也可以執行。每種測試每分鐘最多 5 次。
- 網址只填到主機與連接埠。`http` 會以明文傳送 Token，只能連到內網位址（含 VPN 常用的 `100.64.0.0/10`），其他位址須使用 `https`。
- 更換網址的協定、主機或連接埠後，必須重新填寫憑證，舊的不會送往新的伺服器。只更換 Topic 時不需要。
- 更換目的地後，等待送出與重試中的通知也會改送到新的目的地。建議先停用，測試成功後再啟用。
- 不會同時送往多個伺服器，失敗時也不會改走其他路徑。

**經由 Cloudflare Access 發送（選用）**

ntfy 的公開網址受 Cloudflare Access 保護時，服務可用服務憑證通過：

1. 在 **Zero Trust → Access controls → Service credentials** 建立 Service Token，記下 Client ID 與 Client Secret。
2. 在 ntfy 的 Access 應用程式新增動作為 **Service Auth** 的政策，條件選這個 Service Token。動作選 Allow 仍會要求登入。
3. 在後台勾選「經由 Cloudflare Access 連線」，填入兩個值。只貼上內容，不要包含 `CF-Access-Client-Id:` 等標頭名稱。

網址須使用 `https`，ntfy 的 Token 仍然必填。這裡不需要 Application AUD，也不需要手機的憑證。取消勾選並儲存後，兩個值會一併清除。

#### 3. 讓手機連得到

在 Tunnel 新增另一個公開主機名稱，例如 `ntfy.example.com`，服務位址依通道所在位置填寫：

| 通道位置 | 服務位址 |
|---|---|
| 同一台主機，直接執行 | `http://127.0.0.1:5183` |
| 其他主機，或在容器內執行 | `http://<服務主機的區域網路 IP>:5183`，並在 `deploy/.env` 設定 `NEXTCUEX_BIND=0.0.0.0` |

使用獨立的 ntfy 時，監聽位址由那個 ntfy 設定，與 `NEXTCUEX_BIND` 無關。

ntfy App 無法通過 Cloudflare Access 的信箱登入，因此這個網址不要套用信箱政策，由 ntfy 的帳號保護。想多加一層時，可為手機另外建立服務憑證與 **Service Auth** 政策，再於 App 的「設定 → 進階 → 自訂標頭」填入 `CF-Access-Client-Id` 與 `CF-Access-Client-Secret`。

確認未登入無法讀取：

```bash
curl -sS -o /dev/null -w '%{http_code}\n' 'https://ntfy.example.com/todo/json?poll=1'    # 應為 403
```

#### 4. 設定手機

1. 安裝 ntfy App，在設定的使用者管理新增 `https://ntfy.example.com` 與步驟 1 的手機帳號。
2. 訂閱主題 `todo`，勾選使用其他伺服器並填入同一網址。
3. 允許通知，並將 ntfy 排除在電池最佳化之外，否則手機休眠時可能延遲。

#### 早報與週報

預設關閉，須先在後台啟用通知，否則首次啟動會被拒絕。在 `deploy/.env` 設定後，執行 `docker compose -f deploy/compose.yaml up -d --wait` 生效：

```text
NextCueX__Summary__Daily=true      # 每日 08:00，當天的摘要
NextCueX__Summary__Weekly=true     # 週日 20:00，下週的摘要
```

時間固定為台北時間。服務停止而錯過時，四小時內會補送，超過就略過。

#### 送達與補送

- 每 10 秒檢查一次到期的提醒，送出失敗時以 1 至 15 分鐘的間隔重試。
- 服務中斷後，24 小時內的提醒會補送並註明原定時間，更早的合併成一則漏送通知。
- 完成或取消待辦時，未送出的提醒自動停用，重開待辦不會恢復。
- 在後台停用通知時，提醒與投遞紀錄原樣保留。重新啟用後依上述規則補送，已送出的不會重送，錯過時段的早報與週報略過。
- 修改設定時正在送出的那一則依原本的結果記錄，下一則才使用新設定。
- 通知預設只含標題，手機離線期間最多保留三天。

| 狀態 | 意義 |
|---|---|
| `Pending` | 等待送出，或送出失敗等待重試 |
| `Sent` | ntfy 已接受，**不代表手機已顯示** |
| `Unknown` | 已送出但沒有收到結果，重試時手機只會更新同一則通知 |
| `Missed` | 超過 24 小時未送出 |
| `Cancelled` | 已取消，或待辦已結束 |

還原備份後，備份當時尚未送出的提醒會依上述規則再次送出，請先依[還原](#還原)的步驟隔離核對。ntfy 的帳號與訊息不在備份內。內建的 ntfy 遺失時重新執行 `scripts/setup-notify.sh`，並在後台換上新的 Token，獨立的 ntfy 要另外備份。

#### 停用

在後台的通知設定取消勾選「啟用通知」並儲存，立即生效，設定與既有提醒都會保留。

不再使用內建的 ntfy 時，另外移除容器、刪除 `deploy/.env` 的 `COMPOSE_PROFILES`，並刪除 Tunnel 的主機名稱：

```bash
docker compose -f deploy/compose.yaml --profile notify rm -sf ntfy
```

</details>

### 手機頁（選用）

在家中區域網路以手機瀏覽、搜尋、新增與編輯待辦，與 AI 使用同一份資料。預設關閉，只在 `NextCueX__AllowedOrigins` 列出的網址提供。

> [!WARNING]
> 區域網路連線使用未加密的 HTTP，token 會以明文傳送，只適合可信任的網路。不要將公開網址加入 `NextCueX__AllowedOrigins`。使用內建的 ntfy 時，`NEXTCUEX_BIND=0.0.0.0` 也會開放它的埠，仍由 ntfy 帳號保護。

<details>
<summary><b>設定步驟與使用方式</b></summary>

#### 1. 啟用

在 `deploy/.env` 設定，`192.168.1.10` 改為服務主機的區域網路 IP。已有相同名稱的設定時直接修改，`NextCueX__AllowedHosts` 須保留原有的網域：

```text
NEXTCUEX_BIND=0.0.0.0
NextCueX__AllowedHosts=localhost;127.0.0.1;192.168.1.10
NextCueX__AllowedOrigins=http://192.168.1.10:5180
```

再由[後台](#後台選用)新增手機專用的客戶端，驗證方式選 Bearer Token，權限選讀寫。以手機開啟後台新增，就能直接複製 token。請勿與其他客戶端共用，變更紀錄才能分辨是誰修改的。

```bash
docker compose -f deploy/compose.yaml up -d --wait
```

#### 2. 登入

手機連上同一個 Wi-Fi，以瀏覽器開啟 `http://192.168.1.10:5180`，貼上 token。只需輸入一次。可從瀏覽器選單選「加到主畫面」。

#### 3. 使用

- **今天**列出今天到期、進行中與等待中的事，**逾期**、**待回顧**與**收件匣**各有分頁。沒有日期的事在**搜尋**可以找到。
- 點圓圈即完成，可在數秒內復原。點標題可編輯，也可查看變更紀錄。
- 黃底文字表示 AI 或其他客戶端在一天內改過這筆。
- 編輯期間如果有人先改了同一筆，儲存時會列出雙方的差異，不會直接覆蓋。

手機遺失時，在後台停用或刪除該客戶端即可撤銷。停用手機頁則清空 `NextCueX__AllowedOrigins`。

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
5. 儲存後複製 **Application Audience (AUD) Tag**，稍後填入後台。

登入憑證無法分辨客戶端，因此每個客戶端須使用各自的網址與應用程式。

#### 2. 以假資料啟動測試環境

複製設定檔為 `deploy/.env.remote-test`，除了 token，另外修改：

```text
COMPOSE_PROJECT_NAME=nextcuex-test-remote
NEXTCUEX_ENV_FILE=.env.remote-test
NEXTCUEX_PORT=5181
```

並填寫檔案末端的遠端連線與後台設定。後台的埠改用 `NEXTCUEX_ADMIN_PORT=5185`，避免與正式環境相撞。通道與服務在同一台主機時，不需要 `NEXTCUEX_BIND`。

建立測試用的管理員並啟動，再由後台新增客戶端：驗證方式選 Cloudflare Access，填入步驟 1 的 AUD 與信箱。

```bash
COMPOSE_ENV_FILES=deploy/.env.remote-test scripts/admin.sh import-clients
COMPOSE_ENV_FILES=deploy/.env.remote-test scripts/admin.sh admin-init admin-password.txt
docker compose --env-file deploy/.env.remote-test -f deploy/compose.yaml -f deploy/compose.admin.yaml up -d --build --wait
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

登入失敗時查看服務日誌：

- `沒有 AUD 與信箱都相符的啟用中 Client`：在後台核對 AUD、信箱與啟用狀態。
- `Cloudflare 登入憑證未通過驗證`：後方為原因，例如 `SecurityTokenSignatureKeyNotFoundException` 代表團隊名稱填錯，或服務無法連到 Cloudflare 取得公鑰。
- 沒有以上日誌：檢查 `NextCueX__AllowedHosts`。

#### 5. 改用正式服務

在 `deploy/.env` 填入相同的遠端連線設定並重建容器，由正式環境的後台新增相同的客戶端，再將 Tunnel 的服務位址改為 `5180` 埠，再刪除測試環境：

```bash
docker compose --env-file deploy/.env.remote-test -f deploy/compose.yaml down -v
```

#### 其他客戶端使用 token（選用，未實測）

能自訂標頭的客戶端可沿用具名 token，不必登入。在 Access 建立服務憑證，並於應用程式加上 **Service Auth** 政策，請求附上 `CF-Access-Client-Id`、`CF-Access-Client-Secret` 與原本的 `Authorization: Bearer`。

#### 撤銷與停用

| 目的 | 做法 | 生效時間 |
|---|---|---|
| 撤銷單一客戶端 | 在後台停用或刪除 | 下一次請求 |
| 撤銷登入 | 在 Access 撤銷使用者的工作階段或移除政策 | 最長至存取權杖到期 |
| 停用全部遠端連線 | 刪除 Tunnel 的公開主機名稱，並移除 `NEXTCUEX_BIND` 後重建容器。仍要使用手機頁時保留 `NEXTCUEX_BIND` | 立即 |

重建容器使用 `docker compose -f deploy/compose.yaml up -d --wait`。`restart` 或 `stop` 後再 `start` 不會套用 `deploy/.env` 的變更。

</details>

## 維運

資料放在 `data` 與 `backups` 兩個資料卷，通知憑證的金鑰放在 `keys`，重建容器不受影響。

### 停止與啟動

```bash
docker compose -f deploy/compose.yaml stop      # 停止，主機重新開機後也不會自動啟動
docker compose -f deploy/compose.yaml start     # 再次啟動
```

停止期間不會備份，重新啟動時若當天尚無備份會自動補做。

### 客戶端與 token

每個客戶端（Client）使用各自的名稱與憑證，權限為唯讀或讀寫。設定保存在資料庫，只保存 token 的雜湊。

- 改權限、停用、刪除、重設 token，以及更換 AUD 或信箱，都在**下一次請求**生效，不需重新啟動。已經通過授權、正在處理的請求不會中斷。
- 改名或刪除後，既有歷程仍保留當時的名稱。
- 「最近存取」只記錄通過授權的請求，憑證錯誤、權限不足或超過次數限制的請求不會更新。

`deploy/.env` 的 `NextCueX__Clients__*` 只在**第一次啟動時匯入一次**，之後修改或移除都不影響既有的客戶端，殘留時服務日誌會提醒。確認可用後請刪除這些設定，避免留存 token 明文。

匯入前會檢查整份設定，任一組無效、重複，或使用保留名稱 `system` 時，整批不寫入並拒絕啟動，修正後重新啟動即可。也可以先停在這一步單獨執行：

```bash
scripts/admin.sh import-clients
```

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

### 通知金鑰

ntfy 的 Token 與 Cloudflare 的服務憑證加密後存在資料庫，金鑰放在獨立的 `keys` 資料卷，**不包含在上述備份中**。只取得資料庫或備份的人無法解開憑證，但還原到其他主機時就需要金鑰。

第一次在後台儲存通知設定後，請匯出一份，並與資料庫備份分開保存：

```bash
(umask 077; docker compose -f deploy/compose.yaml exec -T app tar -C /keys -cf - . > nextcuex-keys.tar)
```

更換憑證時，若現有金鑰已超過 90 天會自動新增一把，請重新匯出。舊金鑰仍用來解密，不可刪除目錄中的檔案。

金鑰遺失或不符時，服務會拒絕啟動，不會改用新的金鑰。停止服務後匯入備份的金鑰：

```bash
docker compose -f deploy/compose.yaml run --rm -T --entrypoint tar app -C /keys -xf - < nextcuex-keys.tar
```

沒有金鑰備份時，清除通知憑證並停用通知，服務就能恢復啟動：

```bash
scripts/admin.sh reset-notifications
docker compose -f deploy/compose.yaml up -d --wait      # 使用後台時加上 -f deploy/compose.admin.yaml
```

待辦、提醒、網址與 Topic 都會保留。之後在後台的**通知設定**重填 Token，有使用 Cloudflare Access 時一併重填 Client ID 與 Client Secret，測試成功後再啟用，並重新匯出金鑰。停用期間到期的提醒依[補送規則](#手機提醒選用)處理。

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
| `NOTIFICATION_ISOLATED` | 通知隔離已開啟，不會送出任何通知 |

### 還原演練

在獨立的專案還原，不影響正式資料：

```bash
# 準備開啟通知隔離的設定檔，演練環境才不會把提醒再送到手機
(umask 077; grep -vE '^(COMPOSE_PROFILES|NextCueX__(Ntfy__|Summary__|NotificationIsolation))' deploy/.env > deploy/.env.restore-test)
echo 'NextCueX__NotificationIsolation=true' >> deploy/.env.restore-test
# 還原並顯示待辦與歷程筆數
COMPOSE_PROJECT_NAME=nextcuex-test-restore scripts/admin.sh restore <備份檔路徑>
# 於 5181 埠核對內容
NEXTCUEX_ENV_FILE=.env.restore-test COMPOSE_PROFILES= NEXTCUEX_PORT=5181 docker compose -p nextcuex-test-restore -f deploy/compose.yaml up -d --wait
# 結束後刪除演練環境，不可省略 -p
docker compose -p nextcuex-test-restore -f deploy/compose.yaml down -v
rm deploy/.env.restore-test
```

啟動時的 `NEXTCUEX_ENV_FILE` 與 `COMPOSE_PROFILES=` 都不可省略，否則可能啟動另一個 ntfy，或以沒有隔離的設定啟動。備份包含通知的目的地，因此**一定要開啟通知隔離**，只移除環境設定並不能阻止送出。演練不需要正式的金鑰，也不要匯入。

隔離期間不會送出、測試或消耗任何通知，後台也無法修改或解除，可在 `/api/status` 看到 `NOTIFICATION_ISOLATED`。

### 還原

> [!WARNING]
> 備份包含客戶端、管理員、通知設定與操作紀錄。備份之後才停用、刪除或重設的權限與 token，還原後會**再次有效**，管理密碼與通知目的地也會回到當時的內容。

還原正式環境時，先停用 Tunnel 等外部入口，再依序：

1. 在 `deploy/.env` 加入 `NextCueX__NotificationIsolation=true`。
2. 執行 `scripts/admin.sh restore <備份檔路徑> --replace`，核對列出的客戶端、通知目的地與待送數量。還原後服務會維持停止。

   備份來自 0.8.0 或更早的版本時沒有通知設定。若 `deploy/.env` 已刪除 `NextCueX__Ntfy__*`，請一併移除 `NextCueX__Summary__*`，否則解除隔離後會拒絕啟動。之後在後台重新設定通知，再加回早報與週報。
3. 管理密碼曾經外洩或忘記時，執行 `scripts/admin.sh admin-password` 重設。
4. 以下列命令重建容器，沒有使用後台時省略 `-f deploy/compose.admin.yaml`。**不可使用 `start`**，它不會套用步驟 1 的設定，提醒可能立即送出。

   ```bash
   docker compose -f deploy/compose.yaml -f deploy/compose.admin.yaml up -d --wait
   ```

   確認 `/api/status` 的 `warnings` 有 `NOTIFICATION_ISOLATED` 才繼續，再於後台重新停用、刪除或重設備份之後撤銷過的客戶端。被換下的資料庫仍有當時的操作紀錄，可供對照。
5. 以 `/api/reminders?status=Pending&status=Unknown` 核對待送與仍在重試的提醒，取消已經處理過的。24 小時內的會補送，更早的合併成一則漏送通知。
6. 換到其他主機時，依[通知金鑰](#通知金鑰)匯入對應的金鑰。
7. 移除 `NextCueX__NotificationIsolation`，再執行一次步驟 4 的命令，再於後台確認目的地。ntfy 的 Token 或服務憑證在備份之後換過時，請換上目前的內容並測試。
8. 確認無誤後才恢復外部入口。

### 升級

```bash
scripts/admin.sh backup      # 記下檔名，回復時使用
git pull
# 將 deploy/.env 的 NEXTCUEX_VERSION 改為新版本
docker compose -f deploy/compose.yaml up -d --build --wait
```

使用後台時，啟動命令要加上 `-f deploy/compose.admin.yaml`。以下兩段都適用時，可在同一次升級完成。

**由 0.8.0 或更早的版本升級**時，手機通知的設定會從 `deploy/.env` 移到資料庫：

1. 升級前另外保留一份 `deploy/.env`，權限設為 `600`，回退時會用到。
2. 保留原有的 `NextCueX__Ntfy__*`，依上面的步驟升級。服務會先自動備份再移入，網址、Topic、Token 與啟用狀態都不變，Cloudflare Access 預設關閉。設定有誤或金鑰無法保存時不會移入，服務拒絕啟動，可在日誌看到原因。
3. 在後台的**通知設定**測試連線。
4. 刪除 `deploy/.env` 的 `NextCueX__Ntfy__*` 並重建容器，再測試一次。`COMPOSE_PROFILES` 與 `NextCueX__Summary__*` 要保留。
5. 依[通知金鑰](#通知金鑰)匯出金鑰。

升級時沒有 `NextCueX__Ntfy__*` 就會標記為停用，之後再加入也不會生效，須改由後台設定。

**由 0.7.1 或更早的版本升級**時，客戶端會從 `deploy/.env` 移到資料庫：

1. 升級前另外保留一份 `deploy/.env`，權限設為 `600`，回退時會用到。
2. 保留原有的 `NextCueX__Clients__*`，依上面的步驟升級。服務會先自動備份，再整批匯入，原本的 token、登入與權限都不變。設定有誤時不會匯入任何一組，服務拒絕啟動，可在日誌看到是哪一項。
3. 逐一確認各客戶端仍可使用。
4. 刪除 `deploy/.env` 的 `NextCueX__Clients__*`，重建容器後再確認一次。`NextCueX__CloudflareTeam` 要保留。
5. 需要新增或調整客戶端時，啟用[後台](#後台選用)。

升級失敗時，用舊映像搭配升級前的備份回復。舊版本無法開啟升級後的資料庫，因此兩者必須一起換回。舊映像在確認新版本穩定前不要刪除。

```bash
docker compose -f deploy/compose.yaml stop
# 將 deploy/.env 的 NEXTCUEX_VERSION 改回舊版本
scripts/admin.sh restore <升級前的備份檔名> --replace
docker compose -f deploy/compose.yaml up -d --wait --no-build
```

回到 0.8.0 或更早的版本時，還要換回升級前的 `deploy/.env`，之後要重新升級也是從這份設定匯入。啟動前請先核對：

- 0.8.0 與更早的版本不支援以 Cloudflare Access 發送，也不支援通知隔離，請確認 `NextCueX__Ntfy__*` 是仍可使用的連線，或先移除以停用通知。
- 回到 0.7.1 或更早的版本時，先移除其中在升級後已撤銷的客戶端，否則會再次有效。

`--replace` 會將換下的資料庫移到資料卷的 `/data/replaced/`，不會刪除。升級後才新增的內容不在備份中，可取出該檔案，依「還原演練」查看：

```bash
docker compose -f deploy/compose.yaml exec app ls /data/replaced
docker compose -f deploy/compose.yaml cp app:/data/replaced/<時間>/nextcuex.db .
```

### 管理員帳號

後台只有一個固定名稱為 `admin` 的管理員，沒有預設密碼，只能在主機上建立。密碼至少 8 字元，以檔案提供，不會留在命令紀錄：

```bash
(umask 077; read -rsp '新密碼：' p; printf '%s' "$p" > admin-password.txt)
scripts/admin.sh admin-init admin-password.txt         # 首次建立
scripts/admin.sh admin-password admin-password.txt     # 忘記密碼時重設，所有登入隨之失效
rm admin-password.txt
```

命令會短暫停止服務。全新安裝且 `deploy/.env` 沒有任何客戶端時，`admin-init` 會同時建立空的名單，之後由後台新增第一個客戶端。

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
# 以下需要先在後台啟用手機通知，taskId 改為未完成的待辦編號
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
scripts/deploy-test.sh      # 以假資料驗證容器部署、匯入、後台、還原、升級與回退、清除與手機通知，約 6 分鐘，需要 jq
```

不使用容器啟動：

```bash
export NextCueX__DatabasePath=/tmp/nextcuex/nextcuex.db
export NextCueX__Clients__0__Name=dev
export NextCueX__Clients__0__Token="$(openssl rand -hex 32)"
export NextCueX__Clients__0__Access=ReadWrite
dotnet run --project src/NextCueX.Host --configuration Release --no-build
```

token 也可改用 secret 檔，以 `NextCueX__Clients__0__TokenFile` 指定路徑並移除 `Token`。備份與通知金鑰預設放在資料庫旁的 `backups` 與 `keys` 目錄，可用 `NextCueX__BackupPath` 與 `NextCueX__KeyPath` 指定。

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
