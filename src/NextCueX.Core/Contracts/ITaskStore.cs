namespace NextCueX.Core;

public interface ITaskStore
{
    Task<TodoTask?> FindAsync(int id, CancellationToken ct);
    Task<IReadOnlyList<TaskEvent>> ListEventsAsync(int taskId, CancellationToken ct);

    /// <summary>列出各待辦的最後一次異動，只含指定時刻之後發生的，依待辦編號排列。</summary>
    Task<IReadOnlyList<TaskEvent>> ListLatestEventsAsync(DateTime sinceUtc, CancellationToken ct);

    Task<IReadOnlyList<TodoTask>> ListOpenAsync(CancellationToken ct);

    /// <summary>依期限先後列出，無期限排最後，同序以編號排列。dueAtFrom 與 dueAtBefore 是日期區間對應的 UTC 界線。</summary>
    Task<(IReadOnlyList<TodoTask> Items, int Total)> SearchAsync(TaskQuery query, DateTime? dueAtFrom, DateTime? dueAtBefore, CancellationToken ct);

    /// <summary>列出符合檢視的未結束待辦。依回顧日、期限界線或專案排列，同值以編號排列，沒有專案的排最後。</summary>
    Task<(IReadOnlyList<TodoTask> Items, int Total)> ListViewAsync(
        WorkspaceView view, DateTime nowUtc, DateOnly today, int page, int pageSize, CancellationToken ct);

    /// <summary>列出符合狀態與專案的待辦，依編號排列，供回顧規則逐筆判斷。已完成者只含指定期間內完成的，起訖時刻都包含。</summary>
    Task<IReadOnlyList<TodoTask>> ListForReviewAsync(
        IReadOnlyList<TodoStatus> statuses, string? project, DateTime completedFromUtc, DateTime completedToUtc, CancellationToken ct);

    /// <summary>列出多筆待辦可能變更過狀態的歷程。只以文字縮小範圍，呼叫端仍須核對內容。</summary>
    Task<IReadOnlyList<TaskEvent>> ListStatusEventsAsync(IReadOnlyList<int> taskIds, CancellationToken ct);

    /// <summary>列出多筆待辦在指定時刻或之後仍等待送出的提醒。</summary>
    Task<IReadOnlyList<Reminder>> ListPendingRemindersAsync(IReadOnlyList<int> taskIds, DateTime fromUtc, CancellationToken ct);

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
