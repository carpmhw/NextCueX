using System.Text.Json;

namespace NextCueX.Core;

/// <summary>通知目前是否可用，供提醒、MCP 與狀態查詢使用。只讀開關，不接觸憑證。</summary>
public sealed class NotificationState(INotificationStore store, NotificationOptions options)
{
    // 隔離時視為未啟用，因為提醒不會送出。
    public async Task<bool> IsEnabledAsync(CancellationToken ct) => !options.Isolated && (await store.GetAsync(ct)).Enabled;
}

/// <summary>管理員對通知設定的查詢、修改與測試。成功與失敗都留下紀錄。</summary>
public sealed partial class NotificationService(IClientStore store, INotificationStore channels, ISummaryStore summaries, TaskService tasks,
    ICredentialProtector protector, INotificationTester tester, NotificationOptions options, TimeProvider clock)
{
    public const string AuditTarget = "通知設定";

    // 讀取目前的設定。
    public async Task<NotificationView> GetAsync(CancellationToken ct) => NotificationView.From(await channels.GetAsync(ct), options.Isolated);

    // 修改設定，下一次請求與投遞即套用。
    public Task<NotificationView> UpdateAsync(UpdateNotifications command, CancellationToken ct) =>
        WriteAsync(AuditAction.UpdateNotifications, AuditTarget, command.RequestId, command with { RequestId = null }, async (session, now) =>
        {
            var channel = await session.GetNotificationsAsync(ct);
            CheckVersion(channel.Version, command.ExpectedVersion, AuditTarget);
            var detail = channel.Apply(command, protector);
            return (NotificationView.From(channel, options.Isolated), NewEntry(AuditAction.UpdateNotifications, AuditTarget, now, detail));
        }, ct);

    // 核對連線與憑證，不發布訊息。
    public Task<NotificationTestResult> TestConnectionAsync(TestNotifications command, CancellationToken ct) =>
        TestAsync(AuditAction.TestNotificationConnection, AuditTarget, command.RequestId, command.ExpectedVersion, new { command.ExpectedVersion },
            channel => $"版本 {channel.Version}", tester.CheckAccountAsync, ct);

    // 發布一則測試通知。通知停用時也可執行，才能先確認再啟用。
    public Task<NotificationTestResult> SendTestAsync(TestNotifications command, CancellationToken ct) =>
        TestAsync(AuditAction.SendTestNotification, AuditTarget, command.RequestId, command.ExpectedVersion, new { command.ExpectedVersion },
            channel => $"版本 {channel.Version}", tester.PublishTestAsync, ct);

    // 先提交受理紀錄，再於交易外連線。紀錄的結果一開始就是未知，途中中斷時留下的內容仍然正確；
    // 重送只會讀到紀錄，因此同一個請求最多連線一次。describe 產生紀錄內容，也可在此拒絕不適合測試的設定。
    async Task<NotificationTestResult> TestAsync(AuditAction action, string subject, string? requestId, int? expectedVersion, object content,
        Func<NotificationChannel, string> describe, Func<NotificationTarget, Task<NotificationTestOutcome>> run, CancellationToken ct)
    {
        NotificationTarget? target = null;
        AuditEntry? entry = null;
        var accepted = await WriteAsync(action, subject, requestId, content, async (session, now) =>
        {
            var channel = await session.GetNotificationsAsync(ct);
            CheckVersion(channel.Version, expectedVersion, AuditTarget);
            var detail = describe(channel);
            target = channel.Open(protector)
                ?? throw new TodoException(TodoErrorKind.Conflict, "NOTIFY_NOT_CONFIGURED", "尚未儲存通知設定或憑證，無法測試。");
            entry = NewEntry(action, subject, now, detail, CodeOf(NotificationTestOutcome.Unknown));
            return (new NotificationTestResult(NotificationTestOutcome.Unknown, channel.Version), entry);
        }, ct);
        if (target is null)
            return accepted;

        // 已受理就不隨瀏覽器斷線而取消，結果才會留下。時間上限由發送端控制。
        var result = accepted with { Outcome = await run(target) };
        await store.CompleteAsync(requestId!, JsonSerializer.Serialize(result, TodoJson.Options), entry!.Id, CodeOf(result.Outcome));
        return result;
    }

    // 設定異動與測試的共同流程。規則不符時交易已回滾，另外記錄錯誤代碼。
    async Task<T> WriteAsync<T>(AuditAction action, string subject, string? requestId, object content,
        Func<IClientSession, DateTime, Task<(T, AuditEntry)>> apply, CancellationToken ct)
    {
        try
        {
            if (options.Isolated)
                throw new TodoException(TodoErrorKind.Conflict, "NOTIFY_ISOLATED", "目前為部署端的通知隔離模式，不可修改設定或測試。");
            return await store.WriteOnceAsync(clock, requestId, action.ToString(), null, content, apply, ct);
        }
        catch (TodoException error)
        {
            await store.RecordAsync(NewEntry(action, subject, LocalTime.Now(clock).Utc, null, error.Code));
            throw;
        }
    }

    // 確認仍是使用者看到的版本，避免覆蓋其他操作。
    static void CheckVersion(int current, int? expected, string subject)
    {
        if (expected is null)
            throw TodoException.Invalid("缺少 expectedVersion。");
        if (current != expected)
            throw new TodoException(TodoErrorKind.Conflict, "VERSION_CONFLICT", $"{subject}已被其他操作修改，請重新讀取後再試。");
    }

    // 建立管理紀錄。
    static AuditEntry NewEntry(AuditAction action, string subject, DateTime now, string? detail, string result = AuditEntry.Succeeded) =>
        new() { OccurredAtUtc = now, Action = action, Target = subject, Detail = detail, Result = result };

    // 管理紀錄中的結果代碼。
    static string CodeOf(NotificationTestOutcome outcome) =>
        outcome == NotificationTestOutcome.Succeeded ? AuditEntry.Succeeded : $"NOTIFY_{outcome.ToString().ToUpperInvariant()}";
}
