# NextCueX

自架、單人使用的繁體中文 AI 待辦助理。AI 客戶端透過 MCP 操作待辦，REST 提供相同資料。尚未支援遠端連線與正式部署，請只在本機以假資料使用。

## 需求

.NET SDK 10.0.100 以上。

## 建置與測試

```bash
dotnet restore --locked-mode
dotnet build --configuration Release --no-restore
dotnet test --configuration Release --no-build
```

## 啟動

每個客戶端使用各自的名稱與 token。未設定、重複，或使用保留名稱 `system` 時，服務會拒絕啟動。

```bash
export NextCueX__DatabasePath=/tmp/nextcuex/nextcuex.db
export NextCueX__Clients__0__Name=chatgpt
export NextCueX__Clients__0__Token="$(openssl rand -hex 32)"
export NextCueX__Clients__0__Access=ReadWrite      # 或 ReadOnly
dotnet run --project src/NextCueX.Host --configuration Release --no-build
```

服務預設監聽 `http://127.0.0.1:5180`，啟動時會自動套用資料庫遷移。要改用 secret 檔，以 `NextCueX__Clients__0__TokenFile` 指定檔案路徑，並移除 `Token`。

更換 token 時保留名稱並重啟，歷程仍會歸在同一客戶端。移除該筆設定並重啟即可單獨撤銷。

服務只接受允許清單內的 Host 與 Origin，其他請求一律回 403。預設允許本機名稱、不允許任何瀏覽器來源，可用 `NextCueX__AllowedHosts` 與 `NextCueX__AllowedOrigins` 覆寫，多個值以分號分隔。

## 連接 AI 客戶端

MCP 端點為 `http://127.0.0.1:5180/mcp`（Streamable HTTP），使用與 REST 相同的 token。以 Claude Code 為例：

```bash
claude mcp add --transport http nextcuex http://127.0.0.1:5180/mcp --header "Authorization: Bearer $NextCueX__Clients__0__Token"
```

| 工具 | 類型 | 用途 |
|---|---|---|
| `get_context` | 讀取 | 現在時間、星期、本週與下週起訖日 |
| `list_tasks` | 讀取 | 搜尋與篩選 |
| `get_task` | 讀取 | 單筆最新內容，可附歷程 |
| `get_summary` | 讀取 | 日或週摘要 |
| `create_task` | 寫入 | 新增 |
| `update_task` | 寫入 | 局部修改 |
| `set_task_status` | 寫入 | 完成、取消、重開 |

唯讀 token 看不到也無法呼叫寫入工具。系統不會主動通知，也不支援週期事項。

## API

除了 `/health`，所有路徑都需要 `Authorization: Bearer <token>`。

| 路徑 | 方法 | 用途 |
|---|---|---|
| `/api/tasks` | GET | 查詢，可用 `q`、`project`、`status`（可重複）、`dueFrom`、`dueTo`、`page`、`pageSize` |
| `/api/tasks` | POST | 新增 |
| `/api/tasks/{id}` | GET、PATCH | 讀取、局部修改 |
| `/api/tasks/{id}/status` | POST | 變更狀態、完成、取消、重開 |
| `/api/tasks/{id}/events` | GET | 異動歷程與來源客戶端 |
| `/api/summary` | GET | 摘要，可用 `date` 與 `range=day` 或 `week` |

```bash
api() { curl -sS -H "Authorization: Bearer $NextCueX__Clients__0__Token" -H 'Content-Type: application/json' "$@"; echo; }

api http://127.0.0.1:5180/api/tasks -d '{"requestId":"demo-1","title":"更新 NAS 憑證","dueDate":"2026-12-26"}'
api -X PATCH http://127.0.0.1:5180/api/tasks/1 -d '{"requestId":"demo-2","expectedVersion":1,"patch":{"priority":"High"},"clearFields":["due"]}'
api http://127.0.0.1:5180/api/tasks/1/status -d '{"requestId":"demo-3","expectedVersion":2,"status":"Done"}'
api -G http://127.0.0.1:5180/api/tasks --data-urlencode 'q=憑證'
api 'http://127.0.0.1:5180/api/summary?range=week'
```

- 每次寫入都要有新的 `requestId`。連線中斷時以相同 `requestId` 與內容重送，會得到原結果而不會重複寫入。
- 修改時附上最後讀到的 `version` 作為 `expectedVersion`。回 409 `VERSION_CONFLICT` 時，重新讀取後再決定是否修改。
- `dueDate` 是日期，`dueAt` 是含時差的精確時間，兩者擇一。清除欄位使用 `clearFields`，不可傳 `null`。
- `dateHint` 與 `remindHint` 保留「下個月」等原話，並各自以 `dateHintRecordedOn`、`remindHintRecordedOn` 記錄說話當天的日期，未提供時由服務填入。
- 值為空的欄位不會出現在回應中。
- 寫入回應的 `warnings` 含 `DUE_IN_PAST` 時，表示已寫入但期限早於現在。
- 錯誤格式為 `{"code":"…","message":"…"}`。

## 新增資料庫遷移

```bash
dotnet tool restore
dotnet ef migrations add <名稱> --project src/NextCueX.Infrastructure --startup-project src/NextCueX.Host
```

## 對話評測

以 Claude Code 對假資料執行 B01–B14 與補充案例，每段對話各用獨立的服務與資料庫。會使用你的 Claude 帳號額度。

```bash
dotnet build --configuration Release
python3 evals/run.py --runs 5 --out evals/runs/<名稱>.jsonl
```

更換模型、工具說明或伺服器說明後須重跑。自動判定之外，仍要閱讀對話紀錄確認語意。
