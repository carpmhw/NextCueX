namespace NextCueX.Core;

/// <summary>投遞紀錄。Key 在每次排程中唯一，重試沿用同一筆。</summary>
public sealed record DeliveryView(
    string Key, DeliveryKind Kind, DateTime ScheduledAtUtc, DeliveryStatus Status, int Attempts,
    DateTime? LastAttemptAtUtc, DateTime? NextAttemptAtUtc, string? LastError)
{
    // 由投遞紀錄建立對外內容，下次時間只列仍有效的。
    public static DeliveryView From(Delivery d, DateTime nowUtc) =>
        new(d.Key, d.Kind, d.ScheduledAtUtc, d.Status, d.Attempts, d.LastAttemptAtUtc, d.RetryAt(nowUtc), d.LastError);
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
