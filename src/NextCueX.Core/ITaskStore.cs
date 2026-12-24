namespace NextCueX.Core;

/// <summary>一次成功異動的歷程。Client 為造成異動的客戶端名稱，不含任何 token 資訊。</summary>
public sealed class TaskEvent
{
    /// <summary>保留給匯入等非 token 操作的名稱，客戶端不可冒用。</summary>
    public const string SystemClient = "system";

    public int Id { get; init; }
    public required int TaskId { get; init; }
    public required string Type { get; init; }
    public required string Client { get; init; }
    public required int Version { get; init; }
    public required DateTime OccurredAtUtc { get; init; }
    public required string ChangesJson { get; init; }
}

/// <summary>已成功的寫入請求。目前不清理，因此符合至少保留 30 天；未成功的請求不記錄，可用原識別碼重試。</summary>
public sealed class RequestRecord
{
    public required string RequestId { get; init; }
    public required string ContentHash { get; init; }
    public required string ResponseJson { get; init; }
    public required DateTime CreatedAtUtc { get; init; }
}

public sealed record ReminderRecord(Reminder Reminder, string TaskTitle, IReadOnlyList<Delivery> Deliveries);

public interface ITaskStore
{
    Task<TodoTask?> FindAsync(int id, CancellationToken ct);
    Task<IReadOnlyList<TaskEvent>> ListEventsAsync(int taskId, CancellationToken ct);

    /// <summary>列出各待辦的最後一次異動，只含指定時刻之後發生的，依待辦編號排列。</summary>
    Task<IReadOnlyList<TaskEvent>> ListLatestEventsAsync(DateTime sinceUtc, CancellationToken ct);

    Task<IReadOnlyList<TodoTask>> ListOpenAsync(CancellationToken ct);

    /// <summary>依期限先後列出，無期限排最後，同序以編號排列。dueAtFrom 與 dueAtBefore 是日期區間對應的 UTC 界線。</summary>
    Task<(IReadOnlyList<TodoTask> Items, int Total)> SearchAsync(TaskQuery query, DateTime? dueAtFrom, DateTime? dueAtBefore, CancellationToken ct);

    /// <summary>依提醒時間列出，附上各自的投遞紀錄。界線為提醒時間的 UTC。</summary>
    Task<(IReadOnlyList<ReminderRecord> Items, int Total)> SearchRemindersAsync(ReminderQuery query, DateTime? from, DateTime? before, CancellationToken ct);

    /// <summary>列出有提醒原話、但從未設定過提醒的未結束待辦。</summary>
    Task<IReadOnlyList<TodoTask>> ListUnscheduledHintsAsync(CancellationToken ct);

    /// <summary>列出投遞紀錄，由新到舊。</summary>
    Task<IReadOnlyList<Delivery>> ListDeliveriesAsync(
        IReadOnlyList<DeliveryStatus>? statuses, DateTime? from, DateTime? before, int limit, CancellationToken ct);

    /// <summary>開始寫入並取得寫入鎖。鎖定後才讀取，因此版本與請求識別碼的檢查不會被其他寫入插隊。</summary>
    Task<IWriteSession> BeginWriteAsync(CancellationToken ct);
}

/// <summary>單一寫入交易。未呼叫 CommitAsync 就釋放時全部回滾。</summary>
public interface IWriteSession : IAsyncDisposable
{
    Task<RequestRecord?> FindRequestAsync(string requestId, CancellationToken ct);
    Task<TodoTask?> FindTaskAsync(int id, CancellationToken ct);
    Task<IReadOnlyList<int>> FindOpenByTitleAsync(string title, DateTime createdSinceUtc, CancellationToken ct);

    /// <summary>寫入待辦以取得編號，仍在交易內。</summary>
    Task SaveTaskAsync(TodoTask task, CancellationToken ct);

    Task<Reminder?> FindReminderAsync(int id, CancellationToken ct);
    Task<IReadOnlyList<Reminder>> ListPendingRemindersAsync(int taskId, CancellationToken ct);

    /// <summary>列出待辦仍會嘗試送出的投遞，包含正在送出的。</summary>
    Task<IReadOnlyList<Delivery>> ListOpenDeliveriesAsync(int taskId, CancellationToken ct);

    /// <summary>寫入提醒以取得編號，仍在交易內。</summary>
    Task SaveReminderAsync(Reminder reminder, CancellationToken ct);

    /// <summary>一併寫入已追蹤的異動後提交。提醒的異動由投遞紀錄追查，不產生待辦歷程。</summary>
    Task CommitAsync(TaskEvent? taskEvent, RequestRecord request, CancellationToken ct);
}
