namespace NextCueX.Core;

/// <summary>通知功能的開關。未設定通知管道時不可建立提醒，避免使用者以為會收到。</summary>
public sealed record NotificationOptions(bool Enabled, bool DailySummary = false, bool WeeklySummary = false);

public sealed record CreateReminder(string? RequestId, int? TaskId, string? RemindAt);

public sealed record UpdateReminder(string? RequestId, int? ExpectedVersion, string? RemindAt = null, bool? Cancel = null);

public sealed record ReminderQuery(
    int? TaskId = null, IReadOnlyList<ReminderStatus>? Statuses = null, DateOnly? From = null, DateOnly? To = null, int Page = 1, int PageSize = 50);

/// <summary>提醒的命令與查詢，REST 與 MCP 共用。實際送出由背景排程負責。</summary>
public sealed class ReminderService(ITaskStore store, NotificationOptions options, TimeProvider clock)
{
    // 替未結束的待辦新增提醒，不改動待辦本身。
    public Task<ReminderResult> CreateAsync(CreateReminder command, CancellationToken ct)
    {
        RequireEnabled();
        var taskId = command.TaskId ?? throw TodoException.Invalid("缺少 taskId。");
        var at = LocalTime.ParseInstant(command.RemindAt, "remindAt") ?? throw TodoException.Invalid("缺少 remindAt。");
        return WriteAsync(command.RequestId, "reminder-create", null, new { taskId, at }, async (session, now) =>
        {
            var task = await session.FindTaskAsync(taskId, ct) ?? throw TaskService.NotFound(taskId);
            var reminder = new Reminder { TaskId = taskId, CreatedAtUtc = now };
            Schedule(reminder, task, at, now);
            return (reminder, task);
        }, ct);
    }

    // 改期或取消，兩者擇一。取消不受通知開關影響，停用通知後仍可整理舊提醒。
    public Task<ReminderResult> UpdateAsync(int id, UpdateReminder command, CancellationToken ct)
    {
        var at = LocalTime.ParseInstant(command.RemindAt, "remindAt");
        var cancel = command.Cancel == true;
        if (at is not null == cancel)
            throw TodoException.Invalid("remindAt 與 cancel 須擇一提供。");
        if (!cancel)
            RequireEnabled();
        var expected = command.ExpectedVersion ?? throw TodoException.Invalid("缺少 expectedVersion。");
        return WriteAsync(command.RequestId, "reminder-update", id, new { expected, at, cancel }, async (session, now) =>
        {
            var reminder = await session.FindReminderAsync(id, ct)
                ?? throw new TodoException(TodoErrorKind.NotFound, "REMINDER_NOT_FOUND", $"找不到編號 {id} 的提醒。");
            if (reminder.Version != expected)
                throw new TodoException(TodoErrorKind.Conflict, "VERSION_CONFLICT", $"目前版本為 {reminder.Version}，請重新讀取後再修改。");
            var task = (await session.FindTaskAsync(reminder.TaskId, ct))!;
            if (at is { } time)
                Schedule(reminder, task, time, now);
            else
                reminder.Cancel(now);
            return (reminder, task);
        }, ct);
    }

    // 篩選並分頁，依提醒時間排序。一併列出只有原話、尚未設定提醒的待辦，由使用者逐筆確認後才建立。
    public async Task<ReminderPage> SearchAsync(ReminderQuery query, CancellationToken ct)
    {
        if (query.Page is < 1 or > 1_000_000 || query.PageSize is < 1 or > 100)
            throw TodoException.Invalid("page 須為 1 至 1000000，pageSize 須為 1 至 100。");
        if (query.From > query.To)
            throw TodoException.Invalid("from 不可晚於 to。");
        var (from, before) = LocalTime.RangeUtc(query.From, query.To);
        var (items, total) = await store.SearchRemindersAsync(query, from, before, ct);
        var hints = await store.ListUnscheduledHintsAsync(ct);
        var (_, today) = LocalTime.Now(clock);
        return new([.. items.Select(i => ReminderView.From(i.Reminder, i.TaskTitle, [.. i.Deliveries.Select(DeliveryView.From)]))],
            total, query.Page, query.PageSize,
            [.. hints.Select(t => new UnscheduledHint(t.Id, t.Title, t.RemindHint!, t.RemindHintRecordedOn))], today, LocalTime.Weekday(today));
    }

    // 列出最近 100 筆投遞紀錄，包含早報、週報與漏送通知。日期以排定時間計算。
    public async Task<IReadOnlyList<DeliveryView>> ListDeliveriesAsync(
        IReadOnlyList<DeliveryStatus>? statuses, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var (start, before) = LocalTime.RangeUtc(from, to);
        return [.. (await store.ListDeliveriesAsync(statuses, start, before, 100, ct)).Select(DeliveryView.From)];
    }

    // 執行可安全重送的寫入，並組成回應。
    Task<ReminderResult> WriteAsync(string? requestId, string operation, int? targetId, object content,
        Func<IWriteSession, DateTime, Task<(Reminder Reminder, TodoTask Task)>> apply, CancellationToken ct) =>
        store.WriteOnceAsync<ReminderResult>(clock, requestId, operation, targetId, content, async (session, now, today) =>
        {
            var (reminder, task) = await apply(session, now);
            await session.SaveReminderAsync(reminder, ct);
            return (new ReminderResult(ReminderView.From(reminder, task.Title, null), today, LocalTime.Weekday(today)), null);
        }, ct);

    // 設定時間前的共同檢查。過去的時間會立刻送出，通常是日期換算錯誤，因此拒絕。
    static void Schedule(Reminder reminder, TodoTask task, DateTime at, DateTime now)
    {
        if (task.IsClosed)
            throw new TodoException(TodoErrorKind.Conflict, "TASK_CLOSED", $"待辦目前為 {task.Status}，須先重開才能設定提醒。");
        if (at <= now)
            throw TodoException.Invalid("remindAt 已經過去，請與使用者確認時間。");
        reminder.Schedule(at, now);
    }

    // 沒有通知管道時拒絕設定時間。
    void RequireEnabled()
    {
        if (!options.Enabled)
            throw new TodoException(TodoErrorKind.Conflict, "REMINDERS_DISABLED", "尚未設定通知管道，無法建立提醒。");
    }
}
