# 後台

命令都在儲存庫根目錄執行。

在內網以瀏覽器管理客戶端與手機通知，並查閱操作紀錄。後台預設關閉，使用獨立的 HTTPS 埠，並檢查網域與來源位址。

> [!WARNING]
> 不要將 Tunnel 或反向代理指向後台的埠。後台不提供外網使用，經轉送的請求會被拒絕。

## 1. 啟用

在 `deploy/.env` 加入，`192.168.1.10` 改為服務主機的區域網路 IP：

```text
NEXTCUEX_ADMIN_HOST=192.168.1.10
NEXTCUEX_ADMIN_BIND=192.168.1.10
NEXTCUEX_ADMIN_SOURCES=192.168.1.0/24
```

HTTPS 憑證會自動產生，不需準備。要使用自己的憑證時，請先看[憑證](#憑證)。

依[管理員帳號](#管理員帳號)建立管理員，再啟動服務：

```bash
docker compose -f deploy/compose.yaml -f deploy/compose.admin.yaml up -d --wait
```

啟用後，其他 `docker compose … up` 命令也要加上 `-f deploy/compose.admin.yaml`，否則後台會關閉，待辦不受影響。設定有誤時服務會拒絕啟動，並在日誌指出是哪一項。

## 2. 第一次開啟

以內網的裝置開啟 `https://192.168.1.10:5182/admin`。使用自動產生的憑證時，瀏覽器會先出現警告，請在警告頁檢視憑證，確認 SHA-256 指紋與日誌相同再繼續，大小寫與冒號可以忽略：

```bash
docker compose -f deploy/compose.yaml logs app | grep 後台憑證
```

繼續後應出現登入頁。回應 `SOURCE_NOT_ALLOWED` 時查看日誌中的來源位址：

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

管理員名稱固定為 `admin`，沒有預設密碼，只能在主機上建立。密碼至少 8 字元，命令會短暫停止服務：

```bash
(umask 077; read -rsp '新密碼：' p; printf '%s' "$p" > admin-password.txt)
scripts/admin.sh admin-init admin-password.txt         # 首次建立
scripts/admin.sh admin-password admin-password.txt     # 忘記密碼時重設，所有登入隨之失效
rm admin-password.txt
```

### 全新安裝直接使用後台

不想在 `deploy/.env` 設定第一個客戶端時，先刪除 `NextCueX__Clients__0__` 開頭的三行，只留空 token 會拒絕啟動。完成步驟 1 的 `deploy/.env` 設定，並依上方命令準備密碼檔後，在第一次啟動前建立管理員，會同時建立空的客戶端名單：

```bash
docker compose -f deploy/compose.yaml build
scripts/admin.sh admin-init admin-password.txt
docker compose -f deploy/compose.yaml -f deploy/compose.admin.yaml up -d --wait
```

再登入後台新增第一個客戶端。
