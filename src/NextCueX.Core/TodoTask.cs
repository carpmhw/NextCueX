namespace NextCueX.Core;

public enum TodoStatus { Inbox, Todo, InProgress, Waiting, Someday, Done, Cancelled }

public enum TodoPriority { Low, Normal, High }

/// <summary>單筆待辦。欄位格式由 TaskService 先行驗證，這裡維護欄位之間必須同時成立的規則。</summary>
public sealed class TodoTask
{
    public int Id { get; private set; }
    public required string Title { get; set; }
    public string? Notes { get; set; }
    public string? Project { get; set; }
    public TodoStatus Status { get; private set; }
    public TodoPriority Priority { get; set; }
    public DateOnly? DueDate { get; private set; }
    public DateTime? DueAtUtc { get; private set; }

    /// <summary>期限的 UTC 界線：精確時間為該時刻，日期型為當地隔日零時。供兩型混合排序與逾期判斷。</summary>
    public DateTime? DueOrderUtc { get; private set; }

    public string TimeZone { get; private set; } = "";
    public string? DateHint { get; set; }

    /// <summary>說出 DateHint 當天的當地日期，用來解讀「下個月」等相對說法。與提醒原話分開記錄，更新其中一則才不會改變另一則的意思。</summary>
    public DateOnly? DateHintRecordedOn { get; set; }

    public string? RemindHint { get; set; }
    public DateOnly? RemindHintRecordedOn { get; set; }
    public DateOnly? ReviewDate { get; set; }
    public string? SourceId { get; private set; }
    public DateTime CreatedAtUtc { get; init; }
    public DateTime UpdatedAtUtc { get; private set; }
    public DateTime? CompletedAtUtc { get; private set; }
    public int Version { get; private set; }

    public bool IsClosed => Status is TodoStatus.Done or TodoStatus.Cancelled;

    // 設定期限與時區。兩種期限只能擇一，呼叫端傳入的組合即為最終結果，未傳入者會被清除。
    public void SetDue(DateOnly? date, DateTime? atUtc, TimeZoneInfo zone)
    {
        (DueDate, DueAtUtc, TimeZone) = (date, atUtc, zone.Id);
        DueOrderUtc = atUtc ?? (date is { } day ? LocalTime.StartOfDayUtc(day.AddDays(1), zone) : null);
        RejectSomedayWithDue();
    }

    // 變更狀態並維護完成時間。結束的事項只能先重開回 Todo，避免完成時間被默默覆寫。
    public void SetStatus(TodoStatus status, DateTime nowUtc)
    {
        if (IsClosed && status != TodoStatus.Todo)
            throw new TodoException(TodoErrorKind.Conflict, "INVALID_STATUS_TRANSITION", $"事項目前為 {Status}，須先重開為 Todo。");
        Status = status;
        CompletedAtUtc = status == TodoStatus.Done ? nowUtc : null;
        RejectSomedayWithDue();
    }

    // 標記一次成功的異動。每個寫入操作只可呼叫一次。
    public void Touch(DateTime nowUtc)
    {
        UpdatedAtUtc = nowUtc;
        Version++;
    }

    // 判斷在指定時刻是否逾期。日期型到達隔日零時即逾期，精確時間須超過該時刻；回顧日不影響。
    public bool IsOverdueAt(DateTime utc) =>
        !IsClosed && (DueAtUtc is { } at ? utc > at : DueOrderUtc is { } end && utc >= end);

    // 擋下有期限的 Someday。新增、修改、轉態都會經過，因此放在實體內而非各操作。
    void RejectSomedayWithDue()
    {
        if (Status == TodoStatus.Someday && DueOrderUtc is not null)
            throw new TodoException(TodoErrorKind.Conflict, "SOMEDAY_DUE_CONFLICT", "Someday 不可有期限，請先詢問使用者是否移至 Todo。");
    }
}
