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

        // 寫入事件與請求結果後提交，三者同成同敗。
        public async Task CommitAsync(TaskEvent taskEvent, RequestRecord request, CancellationToken ct)
        {
            db.TaskEvents.Add(taskEvent);
            db.RequestRecords.Add(request);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        // 未提交時由交易的釋放動作回滾。
        public ValueTask DisposeAsync() => transaction.DisposeAsync();
    }
}
