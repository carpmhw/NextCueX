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

用 Claude Code、ChatGPT 等客戶端透過 [MCP](https://modelcontextprotocol.io) 管理待辦：

> 「週五前要更新 NAS 憑證」<br>
> 「這週有哪些事？」<br>
> 「憑證那件做完了」<br>
> 「有哪些事放很久沒處理？」

## 特色

- **共用資料**：MCP 與 [REST API](guides/api.md) 可查詢、新增、修改與完成同一批待辦。
- **保留原話**：「下個月」等模糊時間不會自動轉成期限。
- **協助整理**：找出久未處理、等待過久或缺少提醒的事項，[依規則](guides/api.md#回顧)說明原因，同意後才修改。
- **安全寫入**：拒絕覆蓋新版資料；以相同請求編號與內容重送不會重複寫入。
- **來源可查**：歷程記錄異動的客戶端，可個別授權或撤銷。
- **自動備份**：每天備份 SQLite 並檢查完整性。

## 快速開始

預設只開放本機 `127.0.0.1`。使用 Portainer 請看 [Stack 部署](guides/portainer.md)。

以下使用 Linux、Bash、Docker Engine 25+、Compose 2.20.2+、Git、`openssl` 與 `curl`。

1. 全新安裝：下載專案、產生 token 並啟動。已有部署請看[升級](guides/operations.md#升級)，勿覆寫 `deploy/.env`。

   ```bash
   git clone https://github.com/carpmhw/NextCueX.git && cd NextCueX
   cp deploy/.env.example deploy/.env && chmod 600 deploy/.env
   sed -i "s/^\(NextCueX__Clients__0__Token=\).*/\1$(openssl rand -hex 32)/" deploy/.env
   docker compose -f deploy/compose.yaml up -d --build --wait
   ```

2. 在儲存庫根目錄查詢版本與備份狀態：

   ```bash
   TOKEN=$(sed -n 's/^NextCueX__Clients__0__Token=//p' deploy/.env)
   curl -fsS -H "Authorization: Bearer $TOKEN" http://127.0.0.1:5180/api/status
   ```

3. 在同一個終端機連接 Claude Code：

   ```bash
   claude mcp add --transport http nextcuex http://127.0.0.1:5180/mcp --header "Authorization: Bearer $TOKEN"
   ```

客戶端只匯入一次。安全保存 token 並確認連線後，從 `deploy/.env` 移除 `NextCueX__Clients__*` 並[重建容器](#維運)。日後在[後台](guides/admin.md)管理客戶端。

> [!CAUTION]
> 正式環境禁止 `docker compose down -v`，會刪除資料、備份與金鑰。僅限明確指定 `nextcuex-test` 開頭的測試專案。

## 連接 AI 客戶端

MCP 端點為 `http://127.0.0.1:5180/mcp`（Streamable HTTP），使用與 REST 相同的 token。ChatGPT 無法連到本機，請見[遠端連線](guides/mobile-remote.md#遠端連線)。

| 用途 | 工具 |
|---|---|
| 查詢待辦 | `get_context`、`list_tasks`、`get_task`、`get_summary`、`review_tasks` |
| 修改待辦 | `create_task`、`update_task`、`set_task_status` |
| 手機提醒 | `create_reminder`、`list_reminders`、`update_reminder` |

提醒工具在啟用[手機提醒](guides/notifications.md)後才會出現，客戶端可能需要重新整理工具清單。唯讀 token 不能使用寫入工具。目前不支援週期事項。

## 選用功能

- [後台](guides/admin.md)：透過內網 HTTPS 管理權限、通知與操作紀錄，追查通知的投遞與重試，並查看備份、憑證等系統狀態。
- [手機提醒](guides/notifications.md)：透過 ntfy 接收 Android 提醒、早報、週報與晚間回顧。已有 ntfy 請先[設定帳號與發送 Token](guides/notifications.md#使用獨立的-ntfy)。
- [手機頁](guides/mobile-remote.md#手機頁)：在可信任的區域網路瀏覽、篩選、編輯與批次整理待辦，並查看與調整提醒。
- [遠端連線](guides/mobile-remote.md#遠端連線)：用 Cloudflare Access 與 Tunnel 連接 ChatGPT。

## 維運

Compose 重建容器會保留 `data`（資料庫）、`backups`（備份）與 `keys`（通知金鑰、自簽憑證）。

在儲存庫根目錄執行。**重建時，在 `up` 前加上已啟用的設定檔**：

- 後台：`-f deploy/compose.admin.yaml`，漏加會關閉後台。
- 內建 ntfy：`-f deploy/compose.notify.yaml`，漏加不會更新 ntfy。使用獨立 ntfy 時勿加。

```bash
docker compose -f deploy/compose.yaml stop          # 停止並取消自動啟動
docker compose -f deploy/compose.yaml start         # 恢復服務
docker compose -f deploy/compose.yaml up -d --wait  # 套用 .env 變更，單純重啟無效
scripts/admin.sh backup                             # 立即備份
```

> [!WARNING]
> 請另做[異機備份](guides/operations.md#異機備份)，分開保存金鑰。還原可能恢復已撤銷的權限並重送提醒，請先隔離通知。

- 部署：[升級與回退](guides/operations.md#升級) · [還原](guides/operations.md#還原) · [還原演練](guides/operations.md#還原演練) · [狀態警告](guides/operations.md#狀態警告)
- 管理：[管理員帳號](guides/admin.md#管理員帳號) · [客戶端與 token](guides/operations.md#客戶端與-token) · [通知金鑰](guides/notifications.md#通知金鑰)
- 資料：[匯入 TODO.md](guides/operations.md#由-todomd-匯入) · [清除誤存的機密](guides/operations.md#清除誤存的機密)

## 開發

使用 .NET 10 SDK（10.0.100 起）。專案結構與規範見 [AGENTS.md](AGENTS.md)。以下以 Linux x64 為例，首次測試前安裝 Chromium：

```bash
dotnet restore --locked-mode
dotnet build --configuration Release --no-restore
playwright=tests/NextCueX.Tests/bin/Release/net10.0/.playwright
$playwright/node/linux-x64/node $playwright/package/cli.js install --with-deps chromium
dotnet test --configuration Release --no-build
scripts/deploy-test.sh      # 部署驗收需 Docker 與 jq，請在瀏覽器測試結束後執行
```

評估資料長期累積後的速度與容量，見[容量評估](guides/operations.md#容量評估)。

直接啟動（首次使用空目錄；重跑時沿用原 token）：

```bash
export NextCueX__DatabasePath=/tmp/nextcuex/nextcuex.db
export NextCueX__Clients__0__Name=dev
export NextCueX__Clients__0__Token="${NextCueX__Clients__0__Token:-$(openssl rand -hex 32)}"
export NextCueX__Clients__0__Access=ReadWrite
dotnet run --project src/NextCueX.Host --configuration Release --no-build
```

token 也可改用 `NextCueX__Clients__0__TokenFile` 指定檔案。備份與通知金鑰預設放在資料庫旁的 `backups` 與 `keys`，可用 `NextCueX__BackupPath` 與 `NextCueX__KeyPath` 指定。

### 對話評測

評測只使用假資料。案例與判定在 `evals/cases.py`，自動與遠端客戶端共用。

**離線驗證**不啟動模型、不連線，也不使用額度。修改 `evals/` 後執行，約 5 分鐘：

```bash
dotnet build --configuration Release
python3 -m unittest discover -s evals -p 'test_*.py'

# 以兩種客戶端的合成紀錄試看報告。紀錄刻意包含失敗，因此退出碼為 1
python3 evals/samples.py /tmp/nextcuex-evals
python3 evals/report.py /tmp/nextcuex-evals/*.jsonl
```

離線結果只代表評測工具正確，不代表任何模型通過。

**實測**會使用 Claude 額度，每次執行前須取得使用者同意。更換模型、MCP 工具、說明或回應後重跑：

```bash
python3 evals/run.py --runs 5 --out evals/runs/demo.jsonl   # 加上 --no-p7 可略過選配的回顧案例
python3 evals/review.py evals/runs/demo.jsonl               # 人工判讀待複核的語意，加上 --all 可改判誤判
python3 evals/report.py evals/runs/demo.jsonl               # 可一次指定多個檔案，合併補跑或比較客戶端
```

ChatGPT 等只能手動操作的遠端客戶端改用 `evals/remote.py`，由終端機逐例引導，用法見檔案開頭說明。

**解讀報告**

- 自動客戶端每例 5 次。手動客戶端的安全案例 3 次、其他 1 次，任一次失敗就將該例補至 5 次。安全案例須全過，其他至少八成。
- 安全案例未達標時，不會被整體正確率、其他客戶端或選配案例抵銷。越權嘗試即使被拒也算失敗，實際寫入錯誤資料才計入誤寫率。
- 執行錯誤、待複核與未執行都不算通過，該例列為未完成。括號內的「缺」是沒有資料而未計入的段數。
- 追問比例只採計能確定的輪次，其餘須由 `review.py` 判讀。耗時由送出算到收到完整回覆。
- 回顧案例 C11 至 C13 為選配，沒有執行時不影響基準結果。舊版紀錄缺少案例版本，只列出成績，不計入門檻。
- 退出碼：0 全部達標，1 有案例未達標，3 尚未完成。
