# 手機頁與遠端連線

兩項功能可分別啟用。Compose 命令在儲存庫根目錄執行；[Portainer](portainer.md) 請改用 Stack 環境變數並更新 Stack。

## 手機頁

在家中區域網路以手機瀏覽、搜尋、新增與編輯待辦。預設關閉，只在 `NextCueX__AllowedOrigins` 列出的網址提供。

> [!WARNING]
> 區域網路連線使用未加密的 HTTP，token 會以明文傳送，只適合可信任的網路。不要將公開網址加入 `NextCueX__AllowedOrigins`。使用內建的 ntfy 時，`NEXTCUEX_BIND=0.0.0.0` 也會開放它的埠，仍由 ntfy 帳號保護。變更此設定後，重建時要一併指定 `deploy/compose.notify.yaml`，否則 ntfy 仍使用原本的位址。

### 1. 啟用

在 `deploy/.env` 設定，`192.168.1.10` 改為服務主機的區域網路 IP。`NextCueX__AllowedHosts` 須保留原有的網域：

```text
NEXTCUEX_BIND=0.0.0.0
NextCueX__AllowedHosts=localhost;127.0.0.1;192.168.1.10
NextCueX__AllowedOrigins=http://192.168.1.10:5180
```

重建容器。以下假設已啟用[後台](admin.md)；使用內建 ntfy 時，在 `up` 前再加 `-f deploy/compose.notify.yaml`：

```bash
docker compose -f deploy/compose.yaml -f deploy/compose.admin.yaml up -d --wait
```

再由[後台](admin.md)新增手機專用的客戶端，選 Bearer Token 與讀寫權限。不要與其他客戶端共用，才能分辨是誰修改的。

### 2. 使用

手機連上同一個 Wi-Fi，開啟 `http://192.168.1.10:5180` 並貼上 token，只需輸入一次。

- 點圓圈即完成，可在數秒內復原。點標題可編輯與查看變更紀錄。
- 黃底文字表示 AI 或其他客戶端在一天內改過這筆。
- 有人先改了同一筆時，儲存會列出雙方的差異，不會直接覆蓋。

#### 檢視與篩選

**逾期**與**待回顧**各自列出全部符合的待辦，同一筆可能兩邊都有。**今天**沿用摘要，每筆只出現一次。

**搜尋**分頁上方可以切換檢視：

| 檢視 | 列出的待辦 |
|---|---|
| 全部 | 依關鍵字、專案與狀態篩選，預設列出所有未完成 |
| 未來七天 | 今天起七天內到期、還沒結束的待辦。例如週五會列到下週四 |
| 等待中、進行中、已完成 | 只列該狀態 |
| 專案 | 未完成的待辦依專案分組，沒有專案的排在最後 |

專案名稱要完全相同才會列出。常用的條件可以命名儲存，點名稱即套用。常用篩選只存在這個瀏覽器，token 失效或重新登入時會清除。

#### 快速整理

點待辦右側的「⋯」：

- **明天**：期限改到明天。**延一週**由原期限起算，沒有期限則由今天起算。
- **設為重要**、**移專案**：專案留空代表移出專案。
- **選取多筆**：勾選後一次改狀態或期限。送出前會先列出要修改的待辦。

改期限時，有時刻的會保留原本的時區與時刻，只有日期的不會補上時刻，回顧日與提醒時間也不變。留有「下個月」等時間原話的，設定期限後會移除原話。

一次要整理十幾筆時，請用「選取多筆」。逐筆操作每次都會重新讀取清單，較容易因請求過於頻繁而被暫時擋下。

批次修改會逐筆送出，已成功的不會因為其他筆失敗而復原。結果分成幾種：

| 結果 | 處理方式 |
|---|---|
| 沒有修改 | 依畫面上的原因處理。剛被改過的會列出差異，仍在清單上的保持勾選，確認後可以再送一次 |
| 不確定有沒有改到 | 沒有收到服務的回應。按「再試」不會重複修改 |
| 還沒送出 | 連線中斷或請求過於頻繁時，排除原因後按「再試」繼續，請求過於頻繁須等一分鐘。沒有權限時，請改用具有讀寫權限的 token |

| 畫面提示 | 處理方式 |
|---|---|
| 不確定有沒有改到 | 沒有收到服務的回應。按「再試一次」不會重複修改 |
| 「以後再說」不能有期限 | 先把狀態改成待辦，再設定期限 |
| 這筆已經結束 | 先改回待辦，再改成其他狀態 |
| 因為夏令時間，沒有這個時刻或會出現兩次 | 該時區在那天調整時鐘。請打開待辦，另外指定時刻 |

#### 查看提醒

有提醒的待辦會顯示下次提醒的時間。**提醒**分頁依時間列出所有待辦即將到來的提醒，點標題開啟待辦，點「調整」直接開啟它的提醒。時間都是台北時間。

在待辦的編輯畫面點「提醒與投遞紀錄」，可查看這筆待辦的全部提醒，以及每次排定的時間、結果、嘗試次數與下次重試：

| 標示 | 意思 |
|---|---|
| 等待送出 | 還沒到時間 |
| 時間已過，還沒送出 | 正在重試，或通知目前停用 |
| 已送出 | 通知服務已接受，不代表手機已經顯示 |
| 結果未知 | 送出後沒有收到回應，可能已送達，也可能沒有 |
| 漏送 | 超過 24 小時沒能送出，已改為另發一則漏送通知 |
| 已取消 | 由使用者取消，或待辦結束時一併停用 |
| 已停止重試 | 不會再嘗試這次投遞 |

「提醒尚未確認」表示還沒查完，不代表沒有提醒。請點清單下方的「再查一次提醒」；請求過於頻繁時，須等一分鐘再查。

#### 設定與調整提醒

需要讀寫權限，並已啟用[手機提醒](notifications.md)。在待辦的提醒畫面逐筆操作，每次只影響選取的提醒，不會改變待辦的期限：

- **新增提醒**：選擇日期與時間。同一筆待辦可以設定多個提醒。
- **改期**：改成另一個時間，已送出或已取消的提醒也可以重新排定。
- **稍後提醒**：延後一小時。還沒到時間的從原時間起算，已經過了的從現在起算，送出前會先顯示新的時間。
- **取消提醒**：只適用於等待送出與結果未知的提醒。已經送到手機的通知無法收回。

| 畫面提示 | 處理方式 |
|---|---|
| 通知目前停用 | 先到[後台](admin.md)啟用通知。停用期間仍可查看與取消既有提醒 |
| 只有讀取權限 | 改用具有讀寫權限的 token |
| 這筆待辦已經結束 | 先把待辦改回「待辦」狀態，再設定提醒 |
| 這個提醒剛被改過 | 核對目前內容與你送出的時間，再選擇套用或保留目前內容。已被別人取消時不必再處理 |
| 這個提醒已經有結果 | 已送出或已列為漏送，沒有可取消的通知。請看更新後的狀態 |
| 連不到服務 | 直接再按一次，不會重複設定。按「返回」則會重新讀取實際結果 |

手機遺失時，在後台停用或刪除該客戶端。停用手機頁則清空 `NextCueX__AllowedOrigins` 並重建容器。

## 遠端連線

讓 ChatGPT 等無法連到本機的客戶端使用。Cloudflare Access 負責登入，服務再核對應用程式與信箱。需要 Cloudflare 上的網域與已運作的 Tunnel。

> [!IMPORTANT]
> 先以假資料完成下列設定與測試，通過後才指向正式服務。

### 1. 設定 Cloudflare Access

先建立登入保護，再公開網址。在 Cloudflare 的 **Zero Trust → Access controls → Applications** 新增 **Self-hosted** 應用程式：

1. 公開網域填入要使用的網址，例如 `todo.example.com`，路徑留空。
2. 政策選 **Allow**，條件選 **Emails**，只填自己的信箱。
3. 在進階設定開啟 **Managed OAuth**，允許的重新導向網址填 `https://chatgpt.com/connector/oauth/*`，關閉 localhost 與 loopback 選項。
4. 只有 **Access token lifetime** 設為 15 分鐘。**Grant session duration** 設為 2 週，應用程式與政策的工作階段至少 24 小時，否則 ChatGPT 可能需要頻繁重新登入。
5. 儲存後複製 **Application Audience (AUD) Tag**，稍後填入後台。

登入憑證無法分辨客戶端，因此每個客戶端須使用各自的網址與應用程式。

### 2. 以假資料啟動測試環境

從 `deploy/.env.example` 複製成 `deploy/.env.remote-test`，刪除 `NextCueX__Clients__0__` 開頭的三行。使用全新測試資料卷，設定如下（替換內網 IP、網段、網域與團隊名稱）：

```text
COMPOSE_PROJECT_NAME=nextcuex-test-remote
NEXTCUEX_ENV_FILE=.env.remote-test
NEXTCUEX_PORT=5181
NEXTCUEX_ADMIN_PORT=5185
NEXTCUEX_ADMIN_HOST=192.168.1.10
NEXTCUEX_ADMIN_BIND=192.168.1.10
NEXTCUEX_ADMIN_SOURCES=192.168.1.0/24
NextCueX__AllowedHosts=localhost;127.0.0.1;todo.example.com
NextCueX__CloudflareTeam=your-team.cloudflareaccess.com
```

Tunnel 在同一主機直接執行時，保留預設綁定位址。若在其他主機或容器內，另設 `NEXTCUEX_BIND=192.168.1.10`。此埠使用明文 HTTP，僅限可信任內網。

```bash
remote=(docker compose -p nextcuex-test-remote --env-file deploy/.env.remote-test -f deploy/compose.yaml -f deploy/compose.admin.yaml)
"${remote[@]}" up -d --build --wait
"${remote[@]}" logs app | grep -E '後台憑證|設定碼'
```

開啟 `https://192.168.1.10:5185/admin`，核對指紋，以設定碼建立管理員。新增 Cloudflare Access 客戶端，填入步驟 1 的 AUD 與信箱。

### 3. 將 Tunnel 指向服務

在 Tunnel 加入步驟 1 的網域。服務填 `http://127.0.0.1:5181`；跨主機或容器改填 `http://192.168.1.10:5181`。保留原始 Host，確認匿名請求被 Access 攔截：

```bash
curl -sS -o /dev/null -w '%{http_code}\n' https://todo.example.com/health    # 應為 401
```

若為 200，代表請求未經登入就到達服務，請先移除公開主機名稱，再檢查 Access 應用程式的網域。

### 4. 連接 ChatGPT

在 ChatGPT 網頁版的「外掛程式」新增自訂 MCP 伺服器，網址填 `https://todo.example.com/mcp`，驗證選 **OAuth**，再以步驟 1 的信箱登入。

登入失敗時查看服務日誌：

- `沒有 AUD 與信箱都相符的啟用中 Client`：在後台核對 AUD、信箱與啟用狀態。
- `Cloudflare 登入憑證未通過驗證`：後方為原因，例如 `SecurityTokenSignatureKeyNotFoundException` 代表團隊名稱填錯，或服務無法連到 Cloudflare 取得公鑰。
- 沒有以上日誌：檢查 `NextCueX__AllowedHosts`。

### 5. 改用正式服務

在正式設定加入 `NextCueX__CloudflareTeam`、將公開網域加入 `NextCueX__AllowedHosts`，依通道位置設定 `NEXTCUEX_BIND`。保留正式埠與專案名稱，依[維運](../README.md#維運)重建。從正式後台新增同一客戶端，將 Tunnel 改指向 `5180`，確認可用後在同一個 Bash 終端機刪除測試環境：

```bash
"${remote[@]}" down -v
rm deploy/.env.remote-test
```

### 其他客戶端使用 token（選用，未實測）

能自訂標頭的客戶端可沿用具名 token，不必登入。在 Access 建立服務憑證，並於應用程式加上 **Service Auth** 政策，請求附上 `CF-Access-Client-Id`、`CF-Access-Client-Secret` 與原本的 `Authorization: Bearer`。

### 撤銷與停用

| 目的 | 做法 | 生效時間 |
|---|---|---|
| 撤銷單一客戶端 | 在後台停用或刪除 | 下一次請求 |
| 撤銷登入 | 在 Access 撤銷使用者的工作階段或移除政策 | 最長至存取權杖到期 |
| 停用全部遠端連線 | 刪除 Tunnel 的公開主機名稱，並移除 `NEXTCUEX_BIND` 後重建容器。仍要使用手機頁時保留 `NEXTCUEX_BIND` | 立即 |
