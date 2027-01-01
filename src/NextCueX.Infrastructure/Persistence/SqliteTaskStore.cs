using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using NextCueX.Core;

namespace NextCueX.Infrastructure;

public sealed class SqliteTaskStore(NextCueXDbContext db) : ITaskStore
{
    // 讀取單筆供顯示，不追蹤變更。
    public Task<TodoTask?> FindAsync(int id, CancellationToken ct) =>
        db.Tasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);

    // 版本在單筆待辦內嚴格遞增，因此可作為歷程順序。
    public async Task<IReadOnlyList<TaskEvent>> ListEventsAsync(int taskId, CancellationToken ct) =>
        await db.TaskEvents.AsNoTracking().Where(e => e.TaskId == taskId).OrderBy(e => e.Version).ToListAsync(ct);

    // 由較新的版本是否存在判斷是否為最後一次，沿用待辦與版本的索引。
    public async Task<IReadOnlyList<TaskEvent>> ListLatestEventsAsync(DateTime sinceUtc, CancellationToken ct) =>
        await db.TaskEvents.AsNoTracking()
            .Where(e => e.OccurredAtUtc >= sinceUtc && !db.TaskEvents.Any(later => later.TaskId == e.TaskId && later.Version > e.Version))
            .OrderBy(e => e.TaskId).ToListAsync(ct);

    // 摘要分組規則需要時區換算，因此取回所有未結束事項後在記憶體分組；個人資料量可接受。
    public async Task<IReadOnlyList<TodoTask>> ListOpenAsync(CancellationToken ct) =>
        await db.Tasks.AsNoTracking().Where(t => t.Status != TodoStatus.Done && t.Status != TodoStatus.Cancelled).ToListAsync(ct);

    // 組合篩選條件。關鍵字先跳脫萬用字元，因此 % 與 _ 只比對字面。
    public async Task<(IReadOnlyList<TodoTask> Items, int Total)> SearchAsync(
        TaskQuery query, DateTime? dueAtFrom, DateTime? dueAtBefore, CancellationToken ct)
    {
        var tasks = db.Tasks.AsNoTracking();
        if (query.Keyword is { } keyword)
        {
            var pattern = $"%{keyword.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_")}%";
            tasks = tasks.Where(t => EF.Functions.Like(t.Title, pattern, @"\")
                || EF.Functions.Like(t.Notes!, pattern, @"\")
                || EF.Functions.Like(t.Project!, pattern, @"\"));
        }
        if (query.Project is { } project)
            tasks = tasks.Where(t => t.Project == project);
        if (query.Statuses is { Count: > 0 } statuses)
            tasks = tasks.Where(t => statuses.Contains(t.Status));
        if (dueAtFrom is not null)
            tasks = tasks.Where(t => t.DueDate >= query.DueFrom || t.DueAtUtc >= dueAtFrom);
        if (dueAtBefore is not null)
            tasks = tasks.Where(t => t.DueDate <= query.DueTo || t.DueAtUtc < dueAtBefore);

        var total = await tasks.CountAsync(ct);
        var items = await tasks.OrderBy(t => t.DueOrderUtc == null).ThenBy(t => t.DueOrderUtc).ThenBy(t => t.Id)
            .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToListAsync(ct);
        return (items, total);
    }

    // 逾期條件須與 TodoTask.IsOverdueAt 一致：精確時刻要超過才算，日期型到達界線即算。
    public async Task<(IReadOnlyList<TodoTask> Items, int Total)> ListViewAsync(
        WorkspaceView view, DateTime nowUtc, DateOnly today, int page, int pageSize, CancellationToken ct)
    {
        var open = db.Tasks.AsNoTracking().Where(t => t.Status != TodoStatus.Done && t.Status != TodoStatus.Cancelled);
        var tasks = view switch
        {
            WorkspaceView.Review => open.Where(t => t.ReviewDate <= today).OrderBy(t => t.ReviewDate),
            WorkspaceView.Overdue => open.Where(t => t.DueAtUtc != null ? t.DueAtUtc < nowUtc : t.DueOrderUtc <= nowUtc).OrderBy(t => t.DueOrderUtc),
            _ => open.OrderBy(t => t.Project == null).ThenBy(t => t.Project),
        };
        var total = await tasks.CountAsync(ct);
        return (await tasks.ThenBy(t => t.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct), total);
    }

    // 專案與清單相同，須完全一致。
    public async Task<IReadOnlyList<TodoTask>> ListForReviewAsync(
        IReadOnlyList<TodoStatus> statuses, string? project, DateTime completedFromUtc, DateTime completedToUtc, CancellationToken ct) =>
        await db.Tasks.AsNoTracking()
            .Where(t => statuses.Contains(t.Status) && (project == null || t.Project == project)
                && (t.Status != TodoStatus.Done || (t.CompletedAtUtc >= completedFromUtc && t.CompletedAtUtc <= completedToUtc)))
            .OrderBy(t => t.Id).ToListAsync(ct);

    // 一次取回全部待辦的歷程，避免逐筆查詢。
    public async Task<IReadOnlyList<TaskEvent>> ListStatusEventsAsync(IReadOnlyList<int> taskIds, CancellationToken ct) =>
        await db.TaskEvents.AsNoTracking()
            .Where(e => taskIds.Contains(e.TaskId) && e.ChangesJson.Contains("\"status\":")).ToListAsync(ct);

    // 與歷程相同，一次取回全部待辦的提醒。
    public async Task<IReadOnlyList<Reminder>> ListPendingRemindersAsync(IReadOnlyList<int> taskIds, DateTime fromUtc, CancellationToken ct) =>
        await db.Reminders.AsNoTracking()
            .Where(r => r.Status == ReminderStatus.Pending && r.RemindAtUtc >= fromUtc && taskIds.Contains(r.TaskId)).ToListAsync(ct);

    // 投遞紀錄包含自己的排程，以及告知漏送的合併通知。
    public async Task<(IReadOnlyList<ReminderRecord> Items, int Total)> SearchRemindersAsync(
        ReminderQuery query, DateTime? from, DateTime? before, CancellationToken ct)
    {
        var reminders = db.Reminders.AsNoTracking();
        if (query.TaskId is { } taskId)
            reminders = reminders.Where(r => r.TaskId == taskId);
        if (query.Statuses is { Count: > 0 } statuses)
            reminders = reminders.Where(r => statuses.Contains(r.Status));
        if (from is not null)
            reminders = reminders.Where(r => r.RemindAtUtc >= from);
        if (before is not null)
            reminders = reminders.Where(r => r.RemindAtUtc < before);

        var total = await reminders.CountAsync(ct);
        var items = await reminders.Join(db.Tasks, r => r.TaskId, t => t.Id, (r, t) => new { Reminder = r, t.Title })
            .OrderBy(i => i.Reminder.RemindAtUtc).ThenBy(i => i.Reminder.Id)
            .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToListAsync(ct);
        // SQLite 不支援在同一查詢中附上各筆的清單，因此另外取回再配對。
        var ids = items.Select(i => i.Reminder.Id).ToArray();
        var notices = items.Select(i => i.Reminder.NoticeId).OfType<int>().Distinct().ToArray();
        var deliveries = await db.Deliveries.AsNoTracking()
            .Where(d => ids.Contains(d.ReminderId!.Value) || notices.Contains(d.Id)).OrderBy(d => d.Id).ToListAsync(ct);
        return ([.. items.Select(i => new ReminderRecord(i.Reminder, i.Title,
            [.. deliveries.Where(d => d.ReminderId == i.Reminder.Id || d.Id == i.Reminder.NoticeId)]))], total);
    }

    // 設定過提醒的待辦即使後來取消也不再列出，那已是使用者的決定。
    public async Task<IReadOnlyList<TodoTask>> ListUnscheduledHintsAsync(CancellationToken ct) =>
        await db.Tasks.AsNoTracking()
            .Where(t => t.RemindHint != null && t.Status != TodoStatus.Done && t.Status != TodoStatus.Cancelled
                && !db.Reminders.Any(r => r.TaskId == t.Id))
            .OrderBy(t => t.Id).ToListAsync(ct);

    // 供追查早報、週報與漏送通知，不需要分頁。
    public async Task<IReadOnlyList<Delivery>> ListDeliveriesAsync(
        IReadOnlyList<DeliveryStatus>? statuses, DateTime? from, DateTime? before, int limit, CancellationToken ct)
    {
        var deliveries = db.Deliveries.AsNoTracking();
        if (statuses is { Count: > 0 })
            deliveries = deliveries.Where(d => statuses.Contains(d.Status));
        if (from is not null)
            deliveries = deliveries.Where(d => d.ScheduledAtUtc >= from);
        if (before is not null)
            deliveries = deliveries.Where(d => d.ScheduledAtUtc < before);
        return await deliveries.OrderByDescending(d => d.Id).Take(limit).ToListAsync(ct);
    }

    // Microsoft.Data.Sqlite 預設以 BEGIN IMMEDIATE 開始，一開始就取得寫入鎖；其他寫入會等候而非失敗。
    public async Task<IWriteSession> BeginWriteAsync(CancellationToken ct) =>
        new WriteSession(db, await db.Database.BeginTransactionAsync(ct));

    sealed class WriteSession(NextCueXDbContext db, IDbContextTransaction transaction) : IWriteSession
    {
        // 查詢已成功的請求，供重送判斷。
        public Task<RequestRecord?> FindRequestAsync(string requestId, CancellationToken ct) =>
            db.RequestRecords.AsNoTracking().SingleOrDefaultAsync(r => r.RequestId == requestId, ct);

        // 取得並追蹤要修改的待辦。
        public Task<TodoTask?> FindTaskAsync(int id, CancellationToken ct) =>
            db.Tasks.SingleOrDefaultAsync(t => t.Id == id, ct);

        // 找出近期建立且未結束的同名事項。
        public async Task<IReadOnlyList<int>> FindOpenByTitleAsync(string title, DateTime createdSinceUtc, CancellationToken ct) =>
            await db.Tasks
                .Where(t => t.Title == title && t.CreatedAtUtc >= createdSinceUtc
                    && t.Status != TodoStatus.Done && t.Status != TodoStatus.Cancelled)
                .OrderBy(t => t.Id).Select(t => t.Id).ToListAsync(ct);

        // 新待辦尚未被追蹤，需先加入；既有待辦已由 FindTaskAsync 追蹤。
        public async Task SaveTaskAsync(TodoTask task, CancellationToken ct)
        {
            if (task.Id == 0)
                db.Tasks.Add(task);
            await db.SaveChangesAsync(ct);
        }

        // 取得並追蹤要修改的提醒。
        public Task<Reminder?> FindReminderAsync(int id, CancellationToken ct) =>
            db.Reminders.SingleOrDefaultAsync(r => r.Id == id, ct);

        // 取得並追蹤待辦尚未送出的提醒。
        public async Task<IReadOnlyList<Reminder>> ListPendingRemindersAsync(int taskId, CancellationToken ct) =>
            await db.Reminders.Where(r => r.TaskId == taskId && r.Status == ReminderStatus.Pending).OrderBy(r => r.Id).ToListAsync(ct);

        // 取得並追蹤待辦尚未結束的投遞。
        public async Task<IReadOnlyList<Delivery>> ListOpenDeliveriesAsync(int taskId, CancellationToken ct) =>
            await db.Deliveries.Where(d => d.NextAttemptAtUtc != null
                && db.Reminders.Any(r => r.Id == d.ReminderId && r.TaskId == taskId)).ToListAsync(ct);

        // 與待辦相同，只有新提醒需要加入。
        public async Task SaveReminderAsync(Reminder reminder, CancellationToken ct)
        {
            if (reminder.Id == 0)
                db.Reminders.Add(reminder);
            await db.SaveChangesAsync(ct);
        }

        // 寫入事件與請求結果後提交，與先前的異動同成同敗。
        public async Task CommitAsync(TaskEvent? taskEvent, RequestRecord request, CancellationToken ct)
        {
            if (taskEvent is not null)
                db.TaskEvents.Add(taskEvent);
            db.RequestRecords.Add(request);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        // 未提交時由交易的釋放動作回滾。
        public ValueTask DisposeAsync() => transaction.DisposeAsync();
    }
}
