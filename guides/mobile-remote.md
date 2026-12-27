# 手機頁與遠端連線

命令都在儲存庫根目錄執行。

兩者各自獨立，可以只啟用其中一項。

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

重建容器：

```bash
docker compose -f deploy/compose.yaml up -d --wait
```

再由[後台](admin.md)新增手機專用的客戶端，選 Bearer Token 與讀寫權限。不要與其他客戶端共用，才能分辨是誰修改的。

### 2. 使用

手機連上同一個 Wi-Fi，開啟 `http://192.168.1.10:5180` 並貼上 token，只需輸入一次。

- 點圓圈即完成，可在數秒內復原。點標題可編輯與查看變更紀錄。
- 黃底文字表示 AI 或其他客戶端在一天內改過這筆。
- 有人先改了同一筆時，儲存會列出雙方的差異，不會直接覆蓋。

手機遺失時，在後台停用或刪除該客戶端。停用手機頁則清空 `NextCueX__AllowedOrigins`。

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

複製設定檔為 `deploy/.env.remote-test`，除了 token，另外修改：

```text
COMPOSE_PROJECT_NAME=nextcuex-test-remote
NEXTCUEX_ENV_FILE=.env.remote-test
NEXTCUEX_PORT=5181
```

並填寫檔案末端的遠端連線與後台設定，後台的埠改用 `NEXTCUEX_ADMIN_PORT=5185`。通道與服務在同一台主機時，不需要 `NEXTCUEX_BIND`。

依[管理員帳號](admin.md#管理員帳號)準備密碼檔並啟動，再由後台新增客戶端：驗證方式選 Cloudflare Access，填入步驟 1 的 AUD 與信箱。

```bash
COMPOSE_ENV_FILES=deploy/.env.remote-test scripts/admin.sh import-clients
COMPOSE_ENV_FILES=deploy/.env.remote-test scripts/admin.sh admin-init admin-password.txt
docker compose --env-file deploy/.env.remote-test -f deploy/compose.yaml -f deploy/compose.admin.yaml up -d --build --wait
```

設定 `NEXTCUEX_BIND=0.0.0.0` 後，區域網路的裝置也能連到此埠，且連線是未加密的 HTTP，只適合可信任的網路。要以防火牆限制來源時，須設定於 `DOCKER-USER` 鏈，`ufw` 的一般規則對 Docker 發布的埠無效。

### 3. 將 Tunnel 指向服務

在既有 Tunnel 新增公開主機名稱，網域與步驟 1 相同，服務填 `http://<服務主機的區域網路 IP>:5181`。以不需驗證的健康檢查確認登入保護已生效：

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

在 `deploy/.env` 填入相同的遠端連線設定並重建容器，由正式環境的後台新增相同的客戶端，將 Tunnel 改指向 `5180` 埠，再刪除測試環境：

```bash
docker compose --env-file deploy/.env.remote-test -f deploy/compose.yaml down -v
```

### 其他客戶端使用 token（選用，未實測）

能自訂標頭的客戶端可沿用具名 token，不必登入。在 Access 建立服務憑證，並於應用程式加上 **Service Auth** 政策，請求附上 `CF-Access-Client-Id`、`CF-Access-Client-Secret` 與原本的 `Authorization: Bearer`。

### 撤銷與停用

| 目的 | 做法 | 生效時間 |
|---|---|---|
| 撤銷單一客戶端 | 在後台停用或刪除 | 下一次請求 |
| 撤銷登入 | 在 Access 撤銷使用者的工作階段或移除政策 | 最長至存取權杖到期 |
| 停用全部遠端連線 | 刪除 Tunnel 的公開主機名稱，並移除 `NEXTCUEX_BIND` 後重建容器。仍要使用手機頁時保留 `NEXTCUEX_BIND` | 立即 |
