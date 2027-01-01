# 後台

後台供內網管理客戶端、手機通知與操作紀錄。一般 Compose 預設關閉，以下命令在儲存庫根目錄執行。[Portainer 部署](portainer.md)已啟用後台。

> [!WARNING]
> 不要將 Tunnel 或反向代理指向後台的埠。後台不提供外網使用，經轉送的請求會被拒絕。

## 1. 啟用

在 `deploy/.env` 設定主機內網 IP 與允許連線的來源。來源可填 IP 或網段，多筆用分號分隔：

```text
NEXTCUEX_ADMIN_HOST=192.168.1.10
NEXTCUEX_ADMIN_BIND=192.168.1.10
NEXTCUEX_ADMIN_SOURCES=192.168.1.0/24
```

預設自動產生 HTTPS 憑證。若要[自備憑證](#憑證)，請先設定再啟動：

```bash
docker compose -f deploy/compose.yaml -f deploy/compose.admin.yaml up -d --wait
```

啟用後，其他 `docker compose … up` 命令也要加上 `-f deploy/compose.admin.yaml`，否則後台會關閉，待辦不受影響。設定有誤時服務會拒絕啟動，並在日誌指出是哪一項。

## 2. 第一次開啟

以內網的裝置開啟 `https://192.168.1.10:5182/admin`。使用自動產生的憑證時，瀏覽器會先出現警告，請在警告頁檢視憑證，確認 SHA-256 指紋與日誌相同再繼續，大小寫與冒號可以忽略：

```bash
docker compose -f deploy/compose.yaml logs app | grep 後台憑證
```

還沒有管理員時會顯示設定頁。從日誌取得設定碼，與新密碼一起輸入，建立後會直接登入：

```bash
docker compose -f deploy/compose.yaml logs app | grep 設定碼 | tail -1
```

設定碼限用一次，重啟即更換。已建立管理員卻再看到設定頁時，先停機核對資料庫。

回應 `SOURCE_NOT_ALLOWED` 時查看日誌中的來源位址：

```bash
docker compose -f deploy/compose.yaml logs app | grep 拒絕後台連線
```

在服務主機本身開啟時，來源會是 Docker 的閘道位址。如果**其他裝置**也都顯示為閘道位址（例如 rootless Docker 或 Docker Desktop），代表無法分辨來源，請不要啟用後台，也不要放寬允許的來源。

## 3. 管理客戶端

以帳號 `admin` 登入，閒置 30 分鐘或服務重新啟動後須重新登入。

- 新客戶端預設為唯讀。驗證方式可選 Bearer Token 或 Cloudflare Access，建立後不可更改。
- Token **只顯示一次**，遺失時請重設，舊的立即失效。
- 停用可隨時恢復並沿用原本的憑證，刪除無法復原。
- 顯示「連不到服務，結果尚未確認」時，再按一次即可，不會重複執行。

## 4. 安排早報、週報與晚間回顧

「摘要排程」設定各報別的星期、時間，以及沒有事項時是否傳送，規則見[手機提醒](notifications.md#早報週報與晚間回顧)。

- **下一次**：下一個尚未排定的時段。通知停用或隔離時顯示「已暫停」，設定仍會保留。
- **預覽**：以目前的待辦計算今天的內容，只顯示筆數，不會傳送。
- **傳送模擬摘要**：實際發布一則標明測試的假資料到已儲存的目的地。通知停用時不可使用，結果的意義與[測試通知](notifications.md#2-在後台設定與測試)相同。

## 5. 追查手機通知

「投遞診斷」只供查看，不會重送，也不會連線到 ntfy。為了保護隱私，畫面不含待辦標題、目的地與原始錯誤，可用投遞編號與時間對照。

- **目前狀況**：待送的提醒數（不含早報、週報、晚間回顧與漏送通知）、連續失敗的筆數，以及最近一次被接受、確定未送出與結果未知的時間。不受查詢條件影響。
- **觀測到的中斷**：從首次未成功到下一次被接受，列出最近 10 次。沒有通知要送的期間無從得知，因此不等於停機時間。
- **投遞紀錄**：預設為近 7 天，兩個日期都留空則查詢全部。重試屬於同一筆，展開可看每次嘗試。

| 狀態 | 意義 |
|---|---|
| ntfy 已接受 | 不代表手機已收到 |
| 等待送出 | 還沒送出，或確定沒有送出而等待重試 |
| 結果未知 | 可能已經送達。顯示「不再嘗試」時不會再送 |
| 未送出 | 確定沒有送出，也不再嘗試。標示「空報已略過」時是依設定不傳送，不算失敗 |

| 失敗原因 | 查核方向 |
|---|---|
| 驗證或授權遭拒 | Token、Topic 的發送權限，或 Cloudflare Access 的憑證與政策 |
| 請求過於頻繁 | ntfy 或中間代理的頻率限制 |
| 連線失敗 | 網址、網域解析、HTTPS 憑證，以及 ntfy 是否執行中。該次為結果未知時，代表送出後連線中斷，可能已經送達 |
| 逾時 | 15 秒內沒有回應，可能已經送達 |
| 伺服器回應錯誤 | 其他 HTTP 錯誤或轉址，請查看 ntfy 與代理的日誌 |
| 原因不明 | 收到回應，但不是 ntfy 的訊息，可能被帶到登入頁 |

- **連續失敗**：同一筆嘗試至少 3 次仍待重試，與 `/api/status` 的 `NOTIFICATION_FAILING` 使用相同條件，但停用或隔離時 `/api/status` 不會告警。間隔由 1 分鐘逐次加倍，最長 15 分鐘。
- **停用或隔離**：紀錄會保留並顯示「已暫停重試」。恢復後依補送規則處理，不一定會送出。
- **途中中斷的嘗試**：送出途中服務停止時沒有結果可記，只列在該筆的歷程，不計入觀測到的中斷與最近一次的時間。
- **歷程不全**：升級到有這項功能的版本之前，只保留每筆的最後結果，較早的嘗試不會補上。中斷的起點無法確定時也會註明。永久清除待辦會一併刪除它的歷程，中斷依剩下的紀錄計算，起點無法確定的註記也可能消失。

## 憑證

**自動產生的憑證**存放在 `keys` 資料卷，重建容器會沿用。服務在啟動時檢查，30 天內到期（效期 825 天）、`NEXTCUEX_ADMIN_HOST` 已變更或檔案損毀時會更新，日誌會說明原因，瀏覽器須再確認一次。沒有更新卻再次出現警告時，請先核對指紋。已經過期時重新啟動服務即可。私鑰可能外洩時，刪除後重新啟動：

```bash
docker compose -f deploy/compose.yaml exec app rm /keys/admin.pem
docker compose -f deploy/compose.yaml restart app
```

**使用自己的憑證**時，憑證須包含開啟後台時使用的網域或 IP，兩項都要填寫，有誤時服務會拒絕啟動。更換檔案後須重新啟動，到期前請自行更新：

```bash
sudo chown 1654 deploy/certs/admin.key && sudo chmod 400 deploy/certs/admin.key    # 容器以 UID 1654 執行
```

```text
NEXTCUEX_ADMIN_CERTIFICATE=./certs/admin.crt
NEXTCUEX_ADMIN_KEY=./certs/admin.key
```

## 停用

以不含 `compose.admin.yaml` 的命令重建容器，再刪除 `deploy/.env` 的 `NEXTCUEX_ADMIN_` 設定。客戶端維持原有權限。

## 管理員帳號

帳號固定為 `admin`，無預設密碼，密碼須為 8 至 200 字元。忘記密碼只能在主機重設。以下命令會短暫停機；若要首次建立，將 `admin-password` 換成 `admin-init`，兩者擇一：

```bash
file=$(mktemp)
(read -rsp '新密碼：' p && printf '%s' "$p" > "$file")
scripts/admin.sh admin-password "$file"    # 重設後所有登入失效
rm -f "$file"
```

### 全新安裝直接使用後台

不想在 `deploy/.env` 設定第一個客戶端時，先刪除 `NextCueX__Clients__0__` 開頭的三行，只留空 token 會拒絕啟動。完成步驟 1 的 `deploy/.env` 設定後，建置並啟動：

```bash
docker compose -f deploy/compose.yaml -f deploy/compose.admin.yaml up -d --build --wait
```

再依步驟 2 建立管理員，並新增第一個客戶端。在這之前，所有待辦存取都會被拒絕。沒有啟用後台，或資料庫已經存在但尚未匯入客戶端時，沒有客戶端設定仍會拒絕啟動。
