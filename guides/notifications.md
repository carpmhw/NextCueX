# 手機提醒

命令都在儲存庫根目錄執行。

在指定時間將待辦標題送到手機，使用自架的 [ntfy](https://ntfy.sh)。以下為 Android 的設定，iPhone 的即時通知須經 ntfy.sh 中繼，未包含在內。

## 1. 準備 ntfy

請先啟用[後台](admin.md)，再依 ntfy 的位置選擇一種，不要同時使用。

**使用內建的 ntfy**

```bash
scripts/setup-notify.sh      # 啟動 ntfy、建立帳號，並顯示要填入後台的網址、Topic 與 Token
```

Token 與手機密碼只顯示一次。遺失時加上 `--rotate` 更換，舊的立即失效，須到後台換上新的 Token。

之後重建或更新時，要同時指定 `deploy/compose.notify.yaml`，沒有使用後台時省略 `-f deploy/compose.admin.yaml`：

```bash
docker compose -f deploy/compose.yaml -f deploy/compose.admin.yaml -f deploy/compose.notify.yaml up -d --wait
```

漏掉時 ntfy 會繼續執行，但不會套用新的設定，例如 `NEXTCUEX_BIND` 的變更。Docker 會提示有 orphan 容器，不要依提示加上 `--remove-orphans`，它會移除 ntfy 容器（資料仍保留）。

**使用獨立的 ntfy**

在那個 ntfy 準備兩個帳號：手機帳號對主題 `todo` 只能讀取，服務帳號只能發送並建立 Token。ntfy 在同一台主機時，網址也要填區域網路 IP，例如 `http://192.168.1.10:5183`。

> [!WARNING]
> 不要執行 `scripts/setup-notify.sh`，也不要指定 `deploy/compose.notify.yaml`，兩者都會啟動內建的 ntfy。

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
| 其他主機，或在容器內執行 | `http://<服務主機的區域網路 IP>:5183`，並在 `deploy/.env` 設定 `NEXTCUEX_BIND=0.0.0.0` |

修改 `NEXTCUEX_BIND` 後，以步驟 1 的命令重建才會套用到內建的 ntfy。使用獨立的 ntfy 時，監聽位址由那個 ntfy 設定。

ntfy App 無法通過 Access 的信箱登入，這個網址不要套用信箱政策，由 ntfy 的帳號保護。想多加一層時，為手機另外建立服務憑證與 **Service Auth** 政策，再於 App 的「設定 → 進階 → 自訂標頭」填入 `CF-Access-Client-Id` 與 `CF-Access-Client-Secret`。

確認未登入無法讀取：

```bash
curl -sS -o /dev/null -w '%{http_code}\n' 'https://ntfy.example.com/todo/json?poll=1'    # 應為 403
```

## 4. 設定手機

1. 安裝 ntfy App，在設定的使用者管理新增 `https://ntfy.example.com` 與步驟 1 的手機帳號。
2. 訂閱主題 `todo`，勾選使用其他伺服器並填入同一網址。
3. 允許通知，並將 ntfy 排除在電池最佳化之外，否則手機休眠時可能延遲。

## 早報與週報

預設關閉，須先在後台啟用通知，否則首次啟動會被拒絕。在 `deploy/.env` 設定後，執行 `docker compose -f deploy/compose.yaml up -d --wait` 生效：

```text
NextCueX__Summary__Daily=true      # 每日 08:00，當天的摘要
NextCueX__Summary__Weekly=true     # 週日 20:00，下週的摘要
```

時間固定為台北時間，錯過四小時內會補送，超過就略過。

## 送達與補送

- 送出失敗時以 1 至 15 分鐘的間隔重試。
- 服務中斷或停用通知後恢復，24 小時內的提醒會補送並註明原定時間，更早的合併成一則漏送通知。
- 完成或取消待辦時，未送出的提醒自動停用，重開待辦不會恢復。
- 通知預設只含標題，手機離線期間最多保留三天。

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

通知憑證加密後存在資料庫，金鑰放在獨立的 `keys` 資料卷，**不包含在備份中**。第一次儲存通知設定，以及之後更換憑證時，請匯出一份，並與資料庫備份分開保存。舊金鑰仍用來解密，不可刪除目錄中的 `key-*.xml`。後台使用自動產生的憑證時，匯出檔也包含它的私鑰：

```bash
(umask 077; docker compose -f deploy/compose.yaml exec -T app tar -C /keys -cf - . > nextcuex-keys.tar)
```

### 金鑰遺失時的處理

金鑰遺失或不符時，服務會拒絕啟動。停止服務後匯入備份的金鑰：

```bash
docker compose -f deploy/compose.yaml run --rm -T --entrypoint tar app -C /keys -xf - < nextcuex-keys.tar
```

沒有金鑰備份時，清除通知憑證並停用通知，就能恢復啟動。待辦、提醒、網址與 Topic 都會保留，之後在後台重填憑證，並重新匯出金鑰：

```bash
scripts/admin.sh reset-notifications
docker compose -f deploy/compose.yaml up -d --wait      # 使用後台時加上 -f deploy/compose.admin.yaml
```
