# 手機提醒

用自架 [ntfy](https://ntfy.sh) 將待辦標題送到 Android。本文不含 iPhone 的 ntfy.sh 中繼設定。

## 1. 準備 ntfy

先啟用[後台](admin.md)。已有共用服務或使用 Portainer 時，直接看[獨立 ntfy](#使用獨立的-ntfy)。以下 Compose 命令在儲存庫根目錄執行。

**使用內建的 ntfy**

```bash
scripts/setup-notify.sh      # 啟動 ntfy、建立帳號，並顯示要填入後台的網址、Topic 與 Token
```

Token 與手機密碼只顯示一次。遺失時執行 `scripts/setup-notify.sh --rotate`，兩者立即失效，須同步更新後台 Token 與手機密碼。

之後重建或更新時，要同時指定 `deploy/compose.notify.yaml`，沒有使用後台時省略 `-f deploy/compose.admin.yaml`：

```bash
docker compose -f deploy/compose.yaml -f deploy/compose.admin.yaml -f deploy/compose.notify.yaml up -d --wait
```

漏加時 ntfy 仍會執行，但不會套用新設定。即使 Docker 提示 orphan 容器，也不要加 `--remove-orphans`，以免移除 ntfy。

### 使用獨立的 ntfy

> [!WARNING]
> 不要執行 `scripts/setup-notify.sh`，也不要指定 `deploy/compose.notify.yaml`，兩者都會啟動內建的 ntfy。

以下以 `todo` 為例。先確認 ntfy 預設拒絕存取（`deny-all`），且沒有其他規則開放這個主題。若帳號或主題已有人使用，先核對用途與權限，必要時另取名稱。請勿把 CueEchoes 的管理 Token 填入 NextCueX。

| 一般帳號 | `todo` 權限 | 憑證用在哪裡 |
|---|---|---|
| `nextcuex` | 唯寫 | 服務 Token 填入 NextCueX 後台的「通知設定」 |
| `phone` | 唯讀 | 帳號與密碼填入手機 ntfy App |

以下兩種方式擇一。後台網址須從 NextCueX 容器連得到，例如 `http://192.168.1.10:5183`。同主機的獨立容器也不可填 `127.0.0.1`。

**透過 CueEchoes**

1. 在「帳號」按「建立帳號」，分別建立 `nextcuex` 與 `phone`，使用不同的密碼。
2. 在各帳號的權限設定輸入主題 `todo`，依上表選擇「唯寫」或「唯讀」，按「儲存權限」。只登錄主題不會授權。
3. 開啟 `nextcuex` 的 Token 頁，按「建立 Token」，選擇有效期限並確認。明文只顯示一次，請立即安全保存，供步驟 2 使用。

**透過 Portainer Console 或主機命令列**

在 **Containers → ntfy 的容器 → Console** 選 `/bin/sh`，按 **Connect**；或在 ntfy 主機執行 `docker exec -it 容器名稱 /bin/sh`。先用 `ntfy user list` 核對現有帳號與權限。以下以全新帳號為例，逐行執行，依提示設定密碼：

```sh
ntfy user add nextcuex
ntfy access nextcuex todo write-only
ntfy user add phone
ntfy access phone todo read-only
ntfy user list
ntfy token add --label=nextcuex nextcuex
```

只複製最後一行輸出中 `tk_` 開頭的值，不要截圖或貼到 Stack 環境變數。

## 2. 在後台設定與測試

在後台開啟**通知設定**：

1. 填入網址、Topic 與 Token，先不啟用通知，按**儲存設定**。
2. 按**測試連線**，只核對伺服器與帳號，不發布訊息。
3. 按**傳送測試通知**並確認，會實際發布一則通知。
4. 勾選**啟用通知**後再次儲存，立即生效。

| 測試結果 | 意義 |
|---|---|
| 測試連線成功 | 帳號有效，**不代表**可以發送到這個 Topic |
| ntfy 已接受測試通知 | 可以發送，**不代表手機已收到** |
| 驗證或授權遭拒 | 憑證錯誤或沒有發送權限，Cloudflare Access 與 ntfy 都要核對 |
| 被要求轉址 | 可能被帶到登入頁，請核對網址與 Access 政策 |
| 結果未知 | 通知**可能已經送出**，請先查看手機 |

- 網址只填到主機與連接埠。`http` 會以明文傳送 Token，只能連到內網（含 `100.64.0.0/10`），其他位址須使用 `https`。
- 更換伺服器後必須重新填寫憑證，只更換 Topic 時不需要。
- 更換目的地後，等待送出與重試中的通知也會改送過去。建議先停用，測試成功後再啟用。

**經由 Cloudflare Access 發送（選用）**

1. 在 **Zero Trust → Access controls → Service credentials** 建立 Service Token。
2. 在 ntfy 的 Access 應用程式新增動作為 **Service Auth** 的政策，條件選這個 Service Token。動作選 Allow 仍會要求登入。
3. 在後台勾選「經由 Cloudflare Access 連線」，填入 Client ID 與 Client Secret，不含標頭名稱。

網址須使用 `https`，ntfy 的 Token 仍然必填。取消勾選並儲存後，兩個值會一併清除。

## 3. 讓手機連得到

在 Tunnel 新增另一個公開主機名稱，例如 `ntfy.example.com`，服務位址依通道所在位置填寫：

| 通道位置 | 服務位址 |
|---|---|
| 同一台主機，直接執行 | `http://127.0.0.1:5183` |
| 其他主機或容器 | `http://<ntfy 主機的內網 IP>:5183` |

跨主機或容器時，內建 ntfy 須將 `NEXTCUEX_BIND` 設為主機內網 IP，依步驟 1 重建。此設定也會改變待辦服務的綁定位址；若要保留本機連線，可用 `0.0.0.0`，但兩個埠都會對所有介面開放。獨立 ntfy 請在其部署端設定。

ntfy App 無法通過 Access 的信箱登入，這個網址不要套用信箱政策，由 ntfy 的帳號保護。想多加一層時，為手機另外建立服務憑證與 **Service Auth** 政策，再於 App 的「設定 → 進階 → 自訂標頭」填入 `CF-Access-Client-Id` 與 `CF-Access-Client-Secret`。

確認未登入無法讀取：

```bash
curl -sS -o /dev/null -w '%{http_code}\n' 'https://ntfy.example.com/todo/json?poll=1'    # 應為 403
```

## 4. 設定手機

1. 安裝 ntfy App，在設定的使用者管理新增 `https://ntfy.example.com` 與步驟 1 的手機帳號。
2. 訂閱主題 `todo`，勾選使用其他伺服器並填入同一網址。
3. 允許通知，並將 ntfy 排除在電池最佳化之外，否則手機休眠時可能延遲。

## 早報、週報與晚間回顧

預設關閉。先啟用通知，再到後台的**摘要排程**設定，儲存後不需要重新啟動。

| 報別 | 內容 | 預設時間 |
|---|---|---|
| 早報 | 當天的摘要 | 每日 08:00 |
| 週報 | 下一個週一至週日的摘要，不論排在星期幾 | 週日 20:00 |
| 晚間回顧 | 當天完成、逾期，以及到期但還沒完成的事項 | 每日 20:00 |

- 早報與晚間回顧可選多個星期，平日與週末各設一個時間。週報每週一次。時間為台北時間，不區分國定假日。
- 勾選「沒有事項時不傳送」時，當時沒有事項就結束這一期，之後新增也不補送。沒有勾選時會傳送一則提示。
- 錯過時段時，四小時內恢復仍會傳送，滿四小時就略過，失敗後的重試也以此為限。跨過午夜仍以原本的日期計算。
- 每一期只傳送一次。已處理後才改時間或星期，會從下一期開始；關閉報別會停止等待重試的通知。
- 啟用或改時間後，若時段剛過不到四小時，會立即傳送。
- 「傳送模擬摘要」會實際發布一則假資料，用來確認手機上的效果，不影響正式排程。

**沒有使用後台時**，將以下項目加入 `deploy/.env`，依 [README](../README.md#維運) 保留已啟用的 Compose 檔重建。時間固定為上表的預設值，沒有晚間回顧：

```text
NextCueX__Summary__Daily=true
NextCueX__Summary__Weekly=true
```

既有部署升級後會繼續沿用這兩項。在後台儲存過一次之後，改以後台的設定為準，這兩項不再作用，請移除。

## 送達與補送

- 送出失敗時以 1 至 15 分鐘的間隔重試。
- 恢復後補送 24 小時內的提醒，延遲超過 5 分鐘才註明原定時間。更早的合併為漏送通知。
- 完成或取消待辦時，未送出的提醒自動停用，重開待辦不會恢復。
- 一般提醒只送待辦標題。內建 ntfy 保留訊息 72 小時，獨立服務依自身設定。

| 狀態 | 意義 |
|---|---|
| `Pending` | 等待送出，或送出失敗等待重試 |
| `Sent` | ntfy 已接受，**不代表手機已顯示** |
| `Unknown` | 已送出但沒有收到結果，重試時手機只會更新同一則通知 |
| `Missed` | 超過 24 小時未送出 |
| `Cancelled` | 已取消，或待辦已結束 |

ntfy 的帳號與訊息不在備份內。內建的 ntfy 遺失時重新執行 `scripts/setup-notify.sh`，並在後台換上新的 Token。獨立的 ntfy 要另外備份。

## 停用

在後台取消勾選「啟用通知」並儲存，設定與既有提醒都會保留。不再使用內建的 ntfy 時，另外刪除 Tunnel 的主機名稱，並移除容器：

```bash
docker compose -f deploy/compose.yaml -f deploy/compose.notify.yaml rm -sf ntfy
```

## 通知金鑰

通知憑證加密存入資料庫，`keys` **不含在資料庫備份中**。首次儲存與更換憑證後請匯出，與備份分開保管。勿刪除解密用的 `key-*.xml`。匯出檔也含後台自簽憑證與私鑰。Portainer 請用 [Stack 備份命令](portainer.md#備份)。

```bash
(umask 077; docker compose -f deploy/compose.yaml exec -T app tar -C /keys -cf - . > nextcuex-keys.tar)
```

### 金鑰遺失時的處理

除通知隔離模式外，無法解密憑證時即使已停用通知也會拒絕啟動。停機後匯入原金鑰：

```bash
docker compose -f deploy/compose.yaml run --rm -T --entrypoint tar app -C /keys -xf - < nextcuex-keys.tar
```

沒有金鑰備份時，清除通知憑證並停用通知，就能恢復啟動。待辦、提醒、網址與 Topic 都會保留，之後在後台重填憑證，並重新匯出金鑰：

```bash
scripts/admin.sh reset-notifications
docker compose -f deploy/compose.yaml -f deploy/compose.admin.yaml up -d --wait
```
