# API

`/health` 免登入。`/api/*` 使用 `Authorization: Bearer <token>` 或已設定的 [Cloudflare Access](mobile-remote.md#遠端連線)。寫入須有讀寫權限。

| 路徑 | 方法 | 用途 |
|---|---|---|
| `/api/tasks` | GET | 查詢，可用 `q`、`project`、`status`（可重複）、`dueFrom`、`dueTo`、`page`、`pageSize` |
| `/api/tasks` | POST | 新增 |
| `/api/tasks/{id}` | GET、PATCH | 讀取、局部修改 |
| `/api/tasks/{id}/status` | POST | 變更狀態、完成、取消、重開 |
| `/api/tasks/{id}/events` | GET | 異動歷程與來源客戶端 |
| `/api/changes` | GET | 一天內異動過的待辦，各列出最後一次的來源客戶端 |
| `/api/summary` | GET | 摘要，可用 `date` 與 `range=day` 或 `week` |
| `/api/reminders` | GET | 查詢提醒，可用 `taskId`、`status`（可重複）、`from`、`to`、`page`、`pageSize` |
| `/api/reminders` | POST | 新增提醒 |
| `/api/reminders/{id}` | PATCH | 改期或取消提醒 |
| `/api/deliveries` | GET | 最近 100 筆投遞紀錄，包含早報、週報與漏送通知，可用 `status`、`from`、`to` |
| `/api/status` | GET | 版本、最近備份時間與警告 |

- 每次寫入都要有新的 `requestId`。連線中斷時以相同 `requestId` 與內容重送，會得到原結果而不會重複寫入。
- 修改時附上最後讀到的 `version` 作為 `expectedVersion`。回 409 `VERSION_CONFLICT` 時，重新讀取後再決定是否修改。
- `dueDate` 是日期，`dueAt` 是含時差的精確時間，兩者擇一。清除欄位使用 `clearFields`，不可傳 `null`。
- `dateHint` 與 `remindHint` 保留「下個月」等原話，說話日期記在 `dateHintRecordedOn` 與 `remindHintRecordedOn`，未提供時由服務填入。
- 值為空的欄位不會出現在回應中。`warnings` 含 `DUE_IN_PAST` 表示已寫入，但期限早於現在。
- 錯誤格式為 `{"code":"…","message":"…"}`。

## 呼叫範例

`TOKEN` 見[快速開始](../README.md#快速開始)。請用測試資料，將範例編號與版本換成實際回傳值。

```bash
api() { curl -sS -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' "$@"; echo; }

api http://127.0.0.1:5180/api/tasks -d '{"requestId":"demo-1","title":"更新 NAS 憑證","dueDate":"2026-12-26"}'
api -X PATCH http://127.0.0.1:5180/api/tasks/1 -d '{"requestId":"demo-2","expectedVersion":1,"patch":{"priority":"High"},"clearFields":["due"]}'
api http://127.0.0.1:5180/api/tasks/1/status -d '{"requestId":"demo-3","expectedVersion":2,"status":"Done"}'
api -G http://127.0.0.1:5180/api/tasks --data-urlencode 'q=憑證'
api 'http://127.0.0.1:5180/api/summary?range=week'
# 新增或改期須啟用通知，請指定未完成的待辦與未來時間
api http://127.0.0.1:5180/api/reminders -d '{"requestId":"demo-4","taskId":2,"remindAt":"2099-01-01T08:00:00+08:00"}'
# 停用或隔離通知時仍可取消
api -X PATCH http://127.0.0.1:5180/api/reminders/1 -d '{"requestId":"demo-5","expectedVersion":1,"cancel":true}'
```
