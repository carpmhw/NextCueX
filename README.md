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

[特色](#特色) • [快速開始](#快速開始) • [連接 AI](#連接-ai-客戶端) • [選用功能](#選用功能) • [維運](#維運) • [API](guides/api.md) • [開發](#開發)

</div>

NextCueX 讓 Claude Code、ChatGPT 等 AI 客戶端透過 [MCP](https://modelcontextprotocol.io) 管理你的待辦。你只要口述，AI 負責整理成事項、期限與狀態：

> 「週五前要更新 NAS 憑證」<br>
> 「這週有哪些事？」<br>
> 「憑證那件做完了」

服務預設只發布到本機 `127.0.0.1`，後台、遠端連線、手機提醒與手機頁都要自行啟用。

## 特色

- **AI 直接操作**：以 MCP 工具查詢、新增、修改與完成待辦，REST API 使用同一份資料。
- **保留原話**：「下個月」這類模糊的時間照原話記下，不硬套成日期。
- **安全寫入**：資料已被別人改過就拒絕覆蓋，連線中斷後重送也不會重複新增。
- **來源可查**：每個客戶端各有名稱與權限，歷程會記錄是誰改的，也能單獨撤銷。
- **自動備份**：每日備份並檢查完整性，提供還原、回退與清除機密的工具。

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

主機使用 Portainer 時，改依 [Portainer 部署](guides/portainer.md)操作，不需要下載儲存庫。

服務會隨主機自動啟動。`deploy/.env` 的客戶端只在第一次啟動時匯入，之後要新增或調整請啟用[後台](guides/admin.md)。本文的命令都在儲存庫根目錄執行。

> [!CAUTION]
> 正式環境不可執行 `docker compose down -v`，它會同時刪除資料與備份。該命令只用於名稱以 `nextcuex-test` 開頭的專案。

## 連接 AI 客戶端

MCP 端點為 `http://127.0.0.1:5180/mcp`（Streamable HTTP），使用與 REST 相同的 token。ChatGPT 無法連到本機，請見[遠端連線](guides/mobile-remote.md#遠端連線)。

| 用途 | 工具 |
|---|---|
| 查詢待辦 | `get_context`、`list_tasks`、`get_task`、`get_summary` |
| 修改待辦 | `create_task`、`update_task`、`set_task_status` |
| 手機提醒 | `create_reminder`、`list_reminders`、`update_reminder` |

提醒工具在啟用[手機提醒](guides/notifications.md)後才會出現，客戶端可能需要重新整理工具清單。唯讀 token 不能使用寫入工具。目前不支援週期事項。

## 選用功能

| 功能 | 用途 | 需要準備 |
|---|---|---|
| [後台](guides/admin.md) | 新增客戶端、調整權限、撤銷憑證、設定手機通知與查閱操作紀錄 | 可信任的內網 |
| [手機提醒](guides/notifications.md) | 在指定時間通知手機，也可開啟早報與週報 | 後台、Android 手機、手機連得到的網址 |
| [手機頁](guides/mobile-remote.md#手機頁) | 在家用手機瀏覽與編輯待辦 | 可信任的區域網路 |
| [遠端連線](guides/mobile-remote.md#遠端連線) | 讓 ChatGPT 等外部客戶端使用 | Cloudflare 網域與 Tunnel |

## 維運

資料放在 `data` 與 `backups` 資料卷，通知憑證的金鑰與自動產生的後台憑證放在 `keys`，重建容器不受影響。

```bash
docker compose -f deploy/compose.yaml stop            # 停止，主機重新開機後也不會自動啟動
docker compose -f deploy/compose.yaml start           # 再次啟動
docker compose -f deploy/compose.yaml up -d --wait    # 修改 deploy/.env 後重建容器，restart 與 start 不會套用變更
scripts/admin.sh backup                               # 立即備份，平時每天自動執行
```

啟用後台後，`docker compose … up` 都要加上 `-f deploy/compose.admin.yaml`，否則後台會關閉。使用內建的 ntfy 時，再加上 `-f deploy/compose.notify.yaml`。

> [!WARNING]
> 備份與資料在同一台主機，硬碟故障時會一起遺失，請另外設定[異機備份](guides/operations.md#異機備份)。升級後舊版本無法開啟資料庫，還原也可能恢復已撤銷的權限並重送提醒，操作前請先閱讀對應的步驟。

| 要做的事 | 說明 |
|---|---|
| 升級與回退 | [升級](guides/operations.md#升級) |
| 還原備份或演練 | [還原](guides/operations.md#還原)、[還原演練](guides/operations.md#還原演練) |
| 保存或復原通知憑證的金鑰 | [通知金鑰](guides/notifications.md#通知金鑰) |
| 以 Portainer 部署與維運 | [Portainer 部署](guides/portainer.md) |
| 建立管理員、忘記密碼 | [管理員帳號](guides/admin.md#管理員帳號) |
| 了解客戶端設定與 `/api/status` 的警告 | [客戶端與 token](guides/operations.md#客戶端與-token)、[狀態警告](guides/operations.md#狀態警告) |
| 由既有的 `TODO.md` 匯入 | [由 TODO.md 匯入](guides/operations.md#由-todomd-匯入) |
| 永久清除誤存的密碼 | [清除誤存的機密](guides/operations.md#清除誤存的機密) |

REST API 的路徑、寫入規則與範例見 [API](guides/api.md)。

## 開發

以 .NET 10、ASP.NET Core 與 EF Core（SQLite）建置，手機頁與後台為不需建置工具的靜態檔案。專案結構、新增遷移與開發規範見 [AGENTS.md](AGENTS.md)。

需要 .NET SDK 10.0.100 以上。首次執行測試前先安裝 Playwright 的 Chromium：

```bash
dotnet restore --locked-mode
dotnet build --configuration Release --no-restore
playwright=tests/NextCueX.Tests/bin/Release/net10.0/.playwright
$playwright/node/linux-x64/node $playwright/package/cli.js install --with-deps chromium
dotnet test --configuration Release --no-build
scripts/deploy-test.sh      # 以假資料驗證容器部署、匯入、後台、還原、升級與回退、清除、手機通知與 Portainer 設定，約 7 分鐘，需要 jq
```

不使用容器啟動：

```bash
export NextCueX__DatabasePath=/tmp/nextcuex/nextcuex.db
export NextCueX__Clients__0__Name=dev
export NextCueX__Clients__0__Token="$(openssl rand -hex 32)"
export NextCueX__Clients__0__Access=ReadWrite
dotnet run --project src/NextCueX.Host --configuration Release --no-build
```

token 也可改用 `NextCueX__Clients__0__TokenFile` 指定檔案。備份與通知金鑰預設放在資料庫旁的 `backups` 與 `keys`，可用 `NextCueX__BackupPath` 與 `NextCueX__KeyPath` 指定。

### 對話評測

以 Claude Code 對假資料執行，會使用你的 Claude 帳號額度。更換模型、工具說明或伺服器說明後須重跑，並閱讀對話紀錄確認語意：

```bash
dotnet build --configuration Release
python3 evals/run.py --runs 5 --out evals/runs/<名稱>.jsonl
```

ChatGPT 等只能手動操作的遠端客戶端改用 `evals/remote.py`，用法見檔案開頭說明。
