# 後台

命令都在儲存庫根目錄執行。

在內網以瀏覽器管理客戶端與手機通知，並查閱操作紀錄。後台預設關閉，使用獨立的 HTTPS 埠，並檢查網域與來源位址。

> [!WARNING]
> 不要將 Tunnel 或反向代理指向後台的埠。後台不提供外網使用，經轉送的請求會被拒絕。

## 1. 準備憑證

憑證須包含開啟後台時使用的網域或 IP。沒有內網憑證時可自行簽發，瀏覽器會要求確認一次。`192.168.1.10` 改為服務主機的區域網路 IP：

```bash
mkdir -p deploy/certs
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 825 \
  -keyout deploy/certs/admin.key -out deploy/certs/admin.crt \
  -subj '/CN=NextCueX' -addext 'subjectAltName=IP:192.168.1.10'
sudo chown 1654 deploy/certs/admin.key && sudo chmod 400 deploy/certs/admin.key    # 容器以 UID 1654 執行
```

更換憑證後須重新啟動服務。

## 2. 啟用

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

啟用後，其他 `docker compose … up` 命令也要加上 `-f deploy/compose.admin.yaml`，否則後台會關閉，待辦不受影響。設定有誤時服務會拒絕啟動，並在日誌指出是哪一項。

## 3. 核對來源

以內網的裝置開啟 `https://192.168.1.10:5182/admin`，應出現登入頁。回應 `SOURCE_NOT_ALLOWED` 時查看日誌中的來源位址：

```bash
docker compose -f deploy/compose.yaml logs app | grep 拒絕後台連線
```

在服務主機本身開啟時，來源會是 Docker 的閘道位址。如果**其他裝置**也都顯示為閘道位址（例如 rootless Docker 或 Docker Desktop），代表無法分辨來源，請不要啟用後台，也不要放寬允許的來源。

## 4. 管理客戶端

以帳號 `admin` 登入，閒置 30 分鐘或服務重新啟動後須重新登入。

- 新客戶端預設為唯讀。驗證方式可選 Bearer Token 或 Cloudflare Access，建立後不可更改。
- Token **只顯示一次**，遺失時請重設，舊的立即失效。
- 停用可隨時恢復並沿用原本的憑證，刪除無法復原。
- 顯示「連不到服務，結果尚未確認」時，再按一次即可，不會重複執行。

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

不想在 `deploy/.env` 設定第一個客戶端時，先刪除 `NextCueX__Clients__0__` 開頭的三行，只留空 token 會拒絕啟動。完成步驟 1 與步驟 2 的 `deploy/.env` 設定，並依上方命令準備密碼檔後，在第一次啟動前建立管理員，會同時建立空的客戶端名單：

```bash
docker compose -f deploy/compose.yaml build
scripts/admin.sh admin-init admin-password.txt
docker compose -f deploy/compose.yaml -f deploy/compose.admin.yaml up -d --wait
```

再登入後台新增第一個客戶端。
