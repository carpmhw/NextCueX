namespace NextCueX.Core;

public sealed record TaskView(
    int Id, string Title, string? Notes, string? Project, TodoStatus Status, TodoPriority Priority,
    DateOnly? DueDate, DateTimeOffset? DueAt, DateTime? DueAtUtc, string? DueWeekday, bool IsOverdue,
    DateOnly? ReviewDate, string? ReviewWeekday, string TimeZone,
    string? DateHint, DateOnly? DateHintRecordedOn, string? RemindHint, DateOnly? RemindHintRecordedOn, string? SourceId,
    DateTime CreatedAtUtc, DateTime UpdatedAtUtc, DateTime? CompletedAtUtc, int Version)
{
    // 由待辦建立對外內容。是否逾期取決於查詢時刻，因此不儲存。
    public static TaskView From(TodoTask task, DateTime asOfUtc)
    {
        var zone = LocalTime.FindZone(task.TimeZone);
        DateTimeOffset? dueAt = task.DueAtUtc is { } at ? TimeZoneInfo.ConvertTime(new DateTimeOffset(at), zone) : null;
        var dueDay = task.DueDate ?? (dueAt is { } local ? DateOnly.FromDateTime(local.DateTime) : null);
        return new(task.Id, task.Title, task.Notes, task.Project, task.Status, task.Priority,
            task.DueDate, dueAt, task.DueAtUtc, dueDay is { } d ? LocalTime.Weekday(d) : null, task.IsOverdueAt(asOfUtc),
            task.ReviewDate, task.ReviewDate is { } r ? LocalTime.Weekday(r) : null, task.TimeZone,
            task.DateHint, task.DateHintRecordedOn, task.RemindHint, task.RemindHintRecordedOn, task.SourceId,
            task.CreatedAtUtc, task.UpdatedAtUtc, task.CompletedAtUtc, task.Version);
    }
}

/// <summary>單筆讀取的結果。附上伺服器日期，供 AI 核對自己的日期換算。</summary>
public sealed record TaskResult(TaskView Task, DateOnly ServerToday, string ServerTodayWeekday);

/// <summary>寫入結果，會原樣存入請求紀錄供重送時回傳。Warnings 為不影響寫入成功的提醒代碼，CancelledReminders 為因待辦結束而停用的提醒。</summary>
public sealed record WriteResult(TaskView Task, DateOnly ServerToday, string ServerTodayWeekday, IReadOnlyList<int> PossibleDuplicates, IReadOnlyList<string> Warnings,
    IReadOnlyList<int>? CancelledReminders = null);

public sealed record TaskPage(IReadOnlyList<TaskView> Items, int Total, int Page, int PageSize, DateOnly ServerToday, string ServerTodayWeekday);

public sealed record DateRange(DateOnly From, DateOnly To);

/// <summary>
/// 換算相對日期所需的基準，以及供下一次寫入使用的識別碼。
/// 識別碼由伺服器產生，因為語言模型自行編造的 UUID 常常幾乎相同，撞號時會誤回舊結果。
/// </summary>
public sealed record TimeContext(
    DateTimeOffset Now, string TimeZone, DateOnly Today, string Weekday, DateRange ThisWeek, DateRange NextWeek, string NewRequestId);

public sealed record FieldChange(string? From, string? To);

public sealed record EventView(int Id, string Type, string Client, int Version, DateTime OccurredAtUtc, IReadOnlyDictionary<string, FieldChange> Changes);

public sealed record EventList(int TaskId, IReadOnlyList<EventView> Events);

public sealed record ChangeView(int TaskId, string Type, string Client, DateTime OccurredAtUtc);

/// <summary>近期異動。Client 為查詢者自己的名稱，供畫面分辨是不是別人改的。</summary>
public sealed record ChangeList(string Client, IReadOnlyList<ChangeView> Items);

public sealed record SummaryGroup(string Group, string Label, int Count, IReadOnlyList<TaskView> Items);

public sealed record SummaryView(DateOnly From, DateOnly To, DateOnly ServerToday, string ServerTodayWeekday, IReadOnlyList<SummaryGroup> Groups);

/// <summary>投遞紀錄。Key 在每次排程中唯一，重試沿用同一筆。</summary>
public sealed record DeliveryView(
    string Key, DeliveryKind Kind, DateTime ScheduledAtUtc, DeliveryStatus Status, int Attempts,
    DateTime? LastAttemptAtUtc, DateTime? NextAttemptAtUtc, string? LastError)
{
    // 由投遞紀錄建立對外內容。
    public static DeliveryView From(Delivery d) =>
        new(d.Key, d.Kind, d.ScheduledAtUtc, d.Status, d.Attempts, d.LastAttemptAtUtc, d.NextAttemptAtUtc, d.LastError);
}

public sealed record ReminderView(
    int Id, int TaskId, string TaskTitle, DateTimeOffset RemindAt, string RemindWeekday, ReminderStatus Status, int Version,
    IReadOnlyList<DeliveryView>? Deliveries)
{
    // 時間固定以服務時區顯示，與通知內容一致。
    public static ReminderView From(Reminder reminder, string taskTitle, IReadOnlyList<DeliveryView>? deliveries)
    {
        var at = TimeZoneInfo.ConvertTime(new DateTimeOffset(reminder.RemindAtUtc), LocalTime.Default);
        return new(reminder.Id, reminder.TaskId, taskTitle, at, LocalTime.Weekday(DateOnly.FromDateTime(at.DateTime)), reminder.Status, reminder.Version, deliveries);
    }
}

/// <summary>提醒寫入結果，會原樣存入請求紀錄供重送時回傳。</summary>
public sealed record ReminderResult(ReminderView Reminder, DateOnly ServerToday, string ServerTodayWeekday);

/// <summary>只留下提醒原話、尚未設定提醒的待辦。</summary>
public sealed record UnscheduledHint(int TaskId, string Title, string RemindHint, DateOnly? RecordedOn);

public sealed record ReminderPage(
    IReadOnlyList<ReminderView> Items, int Total, int Page, int PageSize, IReadOnlyList<UnscheduledHint> UnscheduledHints,
    DateOnly ServerToday, string ServerTodayWeekday);
