# NextCueX

自架、單人使用的繁體中文 AI 待辦助理。目前完成待辦資料核心與受保護的 REST，尚未提供 MCP、遠端連線或正式部署，請只在本機以假資料使用。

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
export Todo__DatabasePath=/tmp/nextcuex/todo.db
export Todo__Clients__0__Name=chatgpt
export Todo__Clients__0__Token="$(openssl rand -hex 32)"
export Todo__Clients__0__Access=ReadWrite      # 或 ReadOnly
dotnet run --project src/Todo.Host --configuration Release --no-build
```

服務預設監聽 `http://127.0.0.1:5180`，啟動時會自動套用資料庫遷移。要改用 secret 檔，以 `Todo__Clients__0__TokenFile` 指定檔案路徑，並移除 `Token`。

更換 token 時保留名稱並重啟，歷程仍會歸在同一客戶端。移除該筆設定並重啟即可單獨撤銷。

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
api() { curl -sS -H "Authorization: Bearer $Todo__Clients__0__Token" -H 'Content-Type: application/json' "$@"; echo; }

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
- 錯誤格式為 `{"code":"…","message":"…"}`。

## 新增資料庫遷移

```bash
dotnet tool restore
dotnet ef migrations add <名稱> --project src/Todo.Infrastructure --startup-project src/Todo.Host
```
