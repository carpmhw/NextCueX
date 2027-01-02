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
| `/api/review` | GET | [回顧](#回顧)，須提供 `rule`，可用 `project`、`page`、`pageSize` |
| `/api/workspace/tasks` | GET | [手機頁的獨立清單](#手機頁的獨立清單)，須提供 `view`，可用 `page`、`pageSize` |
| `/api/reminders` | GET | 查詢提醒，可用 `taskId`、`status`（可重複）、`from`、`to`、`page`、`pageSize` |
| `/api/reminders` | POST | 新增提醒 |
| `/api/reminders/{id}` | PATCH | 改期或取消提醒 |
| `/api/deliveries` | GET | 最近 100 筆投遞紀錄，包含早報（`Daily`）、週報（`Weekly`）、晚間回顧（`Evening`）與漏送通知，可用 `status`、`from`、`to`。略過的空報為 `Stopped`，`attempts` 為 0 |
| `/api/status` | GET | 版本、最近備份時間與警告 |

- 每次寫入都要有新的 `requestId`。連線中斷時以相同 `requestId` 與內容重送，會得到原結果而不會重複寫入。
- 修改時附上最後讀到的 `version` 作為 `expectedVersion`。回 409 `VERSION_CONFLICT` 時，重新讀取後再決定是否修改。
- `dueDate` 是日期，`dueAt` 是含時差的精確時間，兩者擇一。清除欄位使用 `clearFields`，不可傳 `null`。
- `dateHint` 與 `remindHint` 保留「下個月」等原話，說話日期記在 `dateHintRecordedOn` 與 `remindHintRecordedOn`，未提供時由服務填入。
- 值為空的欄位不會出現在回應中。`warnings` 含 `DUE_IN_PAST` 表示已寫入，但期限早於現在。
- 錯誤格式為 `{"code":"…","message":"…"}`。

## 回顧

`/api/review` 與 MCP 的 `review_tasks` 每次依一項規則列出待辦，結果相同，只供查詢，不會修改資料或送出通知。

| `rule` | 列出的事項 | 依據欄位 |
|---|---|---|
| `Stale` | 未結案，最後異動滿 14 天 | `days`、`lastChangedAt` |
| `Waiting` | 連續等待滿 7 天，修改內容不重新起算 | `days`、`waitingSince` |
| `Inbox` | 仍在收件匣 | |
| `Hints` | 未結案，留有時間或提醒的原話 | `dateHint`、`remindHint` 與各自的說話日期 |
| `NoDue` | 未結案，沒有期限。回顧日不算期限 | |
| `DueWithoutReminder` | 未逾期且在今天至後天到期，期限前沒有等待送出的提醒 | `dueDate` 或 `dueAt`、`dueWeekday` |
| `CompletedThisWeek` | 本週一零時起完成，重開的不列 | `completedAt` |
| `Project` | 指定專案的未結案與本週完成事項，須提供 `project` | 本週完成的附上 `completedAt` |

- 每筆另有編號、標題、專案、狀態、版本與命中原因 `reason`，依編號排序。不含備註。
- `project` 須與專案名稱完全相同。天數以完整的 24 小時計算，日期與時間採用台北時區，`dueAt` 則依該筆待辦的時區。
- `DueWithoutReminder` 的今天至後天是台北日期：`dueDate` 直接比對所填的日期，`dueAt` 先換算成台北日期。是否逾期、提醒是否早於期限，仍依該筆待辦的時區判斷。因此紐約當地還沒過完的「昨天」不算逾期，也不會列入。
- `undetermined` 只在 `Waiting` 提供，是歷程不足而無法判斷的筆數。由 TODO.md 匯入的事項從匯入時起算，實際可能等得更久，因此匯入未滿 7 天時也列入這個筆數。
- `notificationsEnabled` 只在 `DueWithoutReminder` 提供。為 `false` 時，已設定的提醒也不會送出。

## 手機頁的獨立清單

`/api/workspace/tasks` 每次列出一種檢視，只含未結束的待辦。摘要將每筆只歸入一組，這裡則各自查詢，因此等待中又逾期的事項會同時列入逾期與待回顧。MCP 不提供這個查詢。

| `view` | 列出的事項 | 排序 |
|---|---|---|
| `review` | 回顧日在今天以前，含今天 | 回顧日 |
| `overdue` | 已逾期，與各筆的 `isOverdue` 一致 | 期限 |
| `projects` | 全部 | 專案名稱，沒有專案的排最後 |

- 同值依編號排序。回應與 `/api/tasks` 相同，包含 `items`、`total`、`page`、`pageSize` 與 `serverToday`。
- `pageSize` 預設 50，最多 100。`view` 或分頁無效時回 400 `VALIDATION_FAILED`。

## 呼叫範例

`TOKEN` 見[快速開始](../README.md#快速開始)。請用測試資料，將範例編號與版本換成實際回傳值。

```bash
api() { curl -sS -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' "$@"; echo; }

api http://127.0.0.1:5180/api/tasks -d '{"requestId":"demo-1","title":"更新 NAS 憑證","dueDate":"2026-12-26"}'
api -X PATCH http://127.0.0.1:5180/api/tasks/1 -d '{"requestId":"demo-2","expectedVersion":1,"patch":{"priority":"High"},"clearFields":["due"]}'
api http://127.0.0.1:5180/api/tasks/1/status -d '{"requestId":"demo-3","expectedVersion":2,"status":"Done"}'
api -G http://127.0.0.1:5180/api/tasks --data-urlencode 'q=憑證'
api 'http://127.0.0.1:5180/api/summary?range=week'
api -G http://127.0.0.1:5180/api/review -d rule=Project --data-urlencode 'project=搬家'
api 'http://127.0.0.1:5180/api/workspace/tasks?view=overdue'
# 新增或改期須啟用通知，請指定未完成的待辦與未來時間
api http://127.0.0.1:5180/api/reminders -d '{"requestId":"demo-4","taskId":2,"remindAt":"2099-01-01T08:00:00+08:00"}'
# 停用或隔離通知時仍可取消
api -X PATCH http://127.0.0.1:5180/api/reminders/1 -d '{"requestId":"demo-5","expectedVersion":1,"cancel":true}'
```
