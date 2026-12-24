using System.ComponentModel;
using ModelContextProtocol.Server;
using NextCueX.Core;

namespace NextCueX.Host;

/// <summary>提醒的 MCP 工具。未設定通知管道時由 McpSetup 全部隱藏，AI 才不會承諾做不到的事。</summary>
public sealed class ReminderTools(ReminderService reminders)
{
    const string RemindAtHelp = "提醒時間，須含時差，例如 2026-12-23T08:00:00+08:00。必須晚於現在。使用者沒說幾點時先詢問，不可自行補時刻。";

    // 提醒與待辦分開建立，因此說明須交代只成功一半時如何回報。
    [McpServerTool(Name = "create_reminder", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        在指定時間送通知到使用者的手機。使用者說「提醒我」時使用。提醒時間與待辦期限各自獨立，設定提醒不會改變期限。
        待辦還不存在時，先以 create_task 新增，再用回傳的編號設定提醒。只有待辦成功而提醒失敗時，須明說提醒沒有設定。
        成功後複述日期、星期與時間。
        範例：{"taskId":12,"remindAt":"2026-12-23T08:00:00+08:00","requestId":"0b9f6c1e-…-2"} → {"reminder":{"id":3,"taskId":12,"taskTitle":"備份","remindAt":"2026-12-23T08:00:00+08:00","remindWeekday":"週三","status":"Pending","version":1},…}
        錯誤：VALIDATION_FAILED（缺少時差或時間已過）、TASK_NOT_FOUND、TASK_CLOSED（待辦已結束，須先重開）、REQUEST_ID_REUSED。
        """)]
    public Task<ReminderResult> CreateReminder(
        [Description("待辦編號。")] int taskId,
        [Description(RemindAtHelp)] string remindAt,
        [Description(TaskTools.RequestIdHelp)] string requestId,
        CancellationToken ct) =>
        reminders.CreateAsync(new(requestId, taskId, remindAt), ct);

    // 狀態說明刻意強調 Sent 與 Unknown 的界線，避免 AI 宣稱手機已收到。
    [McpServerTool(Name = "list_reminders", ReadOnly = true, OpenWorld = false)]
    [Description("""
        查詢提醒，依時間排序。修改或取消前先用它找出編號與 version。
        狀態：Pending 等待送出；Sent 通知服務已接受，不代表手機已顯示；Unknown 結果未知，不可說已送達；Missed 漏送；Cancelled 已停用。deliveries 為嘗試次數與失敗原因。
        unscheduledHints 是只留下提醒原話、尚未設定提醒的待辦。使用者要處理它們時，先全部列出並逐筆確認日期與時間，取得同意後才逐筆 create_reminder，不可自行推算後直接建立。
        範例：{"statuses":["Missed","Unknown"]} → {"items":[{"id":3,"taskId":12,"taskTitle":"備份","status":"Missed","version":1,…}],"total":1,"unscheduledHints":[],…}
        錯誤：VALIDATION_FAILED（條件無效）。
        """)]
    public Task<ReminderPage> ListReminders(
        CancellationToken ct,
        [Description("只列出這筆待辦的提醒。")] int? taskId = null,
        [Description("只列出這些狀態。")] ReminderStatus[]? statuses = null,
        [Description("提醒時間在此日或之後，格式 yyyy-MM-dd。")] DateOnly? from = null,
        [Description("提醒時間在此日或之前，格式 yyyy-MM-dd。")] DateOnly? to = null,
        [Description("頁碼，從 1 開始。")] int page = 1,
        [Description("每頁筆數，1 至 100。")] int pageSize = 50) =>
        reminders.SearchAsync(new(taskId, statuses, from, to, page, pageSize), ct);

    // 改期與取消共用一個工具，與總計畫的三個工具一致。
    [McpServerTool(Name = "update_reminder", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("""
        改期或取消一筆提醒，remindAt 與 cancel 擇一。已送出的提醒也可改期，例如「延後一小時再提醒」。不會改變待辦的期限或狀態。
        完成或取消待辦時，未送出的提醒會自動停用，不必另外取消。
        收到 VERSION_CONFLICT 時重新讀取，向使用者說明差異，取得同意後才能再改。
        範例：{"id":3,"expectedVersion":1,"requestId":"5d2a…","remindAt":"2026-12-23T09:00:00+08:00"} → {"reminder":{"id":3,"status":"Pending","version":2,…},…}
        錯誤：VERSION_CONFLICT、REMINDER_NOT_FOUND、REMINDER_NOT_PENDING（已送出、漏送或已取消，沒有可取消的通知）、TASK_CLOSED、VALIDATION_FAILED、REQUEST_ID_REUSED。
        """)]
    public Task<ReminderResult> UpdateReminder(
        [Description("提醒編號，不是待辦編號。")] int id,
        [Description(TaskTools.VersionHelp)] int expectedVersion,
        [Description(TaskTools.RequestIdHelp)] string requestId,
        CancellationToken ct,
        [Description(RemindAtHelp)] string? remindAt = null,
        [Description("設為 true 以取消提醒。")] bool cancel = false) =>
        reminders.UpdateAsync(id, new(requestId, expectedVersion, remindAt, cancel), ct);
}
