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

/// <summary>回顧命中的項目。Reason 說明命中原因，其餘選填欄位為該規則的依據。不含備註，需要時另外讀取單筆。</summary>
public sealed record ReviewItem(int Id, string Title, string? Project, TodoStatus Status, int Version, string Reason)
{
    /// <summary>已經過的完整天數，每 24 小時為一天。</summary>
    public int? Days { get; init; }

    public DateTimeOffset? LastChangedAt { get; init; }
    public DateTimeOffset? WaitingSince { get; init; }
    public string? DateHint { get; init; }
    public DateOnly? DateHintRecordedOn { get; init; }
    public string? RemindHint { get; init; }
    public DateOnly? RemindHintRecordedOn { get; init; }
    public DateOnly? DueDate { get; init; }
    public DateTimeOffset? DueAt { get; init; }
    public string? DueWeekday { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
}

/// <summary>
/// 單一規則的回顧結果。Undetermined 為歷程不足或剛匯入而無法判斷等待時間的筆數，只在查詢等待時提供。
/// NotificationsEnabled 只在查詢缺少提醒時提供，停用期間即使有提醒也不會送出。
/// </summary>
public sealed record ReviewPage(
    ReviewRule Rule, IReadOnlyList<ReviewItem> Items, int Total, int Page, int PageSize, int? Undetermined, bool? NotificationsEnabled,
    DateOnly ServerToday, string ServerTodayWeekday);
