using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NextCueX.Core;

namespace NextCueX.Infrastructure;

public enum ImportCategory { 新增, 已存在, 衝突 }

public sealed record ImportItem(int Line, TodoTask Task, ImportCategory Category);

public sealed record ImportPlan(IReadOnlyList<ImportItem> Items, IReadOnlyList<(int Line, string Reason)> Errors)
{
    public bool CanCommit => Errors.Count == 0 && Items.All(i => i.Category != ImportCategory.衝突);

    // 指定分類的筆數。
    public int Count(ImportCategory category) => Items.Count(i => i.Category == category);
}

/// <summary>一次性匯入 TODO.md。以來源編號防止重複，任何一筆有問題就整批不寫入。</summary>
public static class TaskImport
{
    const string EventType = "Imported";

    // 將來源與資料庫比對並分類，不寫入。
    // 「相同」以當初匯入的內容為準，因此事項在匯入後被修改，重送同一份來源仍算已存在。
    public static async Task<ImportPlan> PlanAsync(NextCueXDbContext db, string text)
    {
        var (tasks, errors) = MarkdownTodo.Parse(text);
        var existing = await db.Tasks.AsNoTracking().Where(t => t.SourceId != null).ToDictionaryAsync(t => t.SourceId!);
        var imported = await db.TaskEvents.AsNoTracking().Where(e => e.Type == EventType).ToDictionaryAsync(e => e.TaskId, e => e.ChangesJson);
        return new([.. tasks.Select(t => new ImportItem(t.Line, t.Task,
            !existing.TryGetValue(t.Task.SourceId!, out var current) ? ImportCategory.新增
            : current.CreatedAtUtc == t.Task.CreatedAtUtc && imported.GetValueOrDefault(current.Id) == Changes(t.Task) ? ImportCategory.已存在
            : ImportCategory.衝突))], errors);
    }

    // 在單一交易內重新比對並寫入，避免預覽之後資料已改變。回傳寫入後逐筆讀回核對過的筆數。
    public static async Task<int> CommitAsync(NextCueXDbContext db, string text, DateTime nowUtc)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        var plan = await PlanAsync(db, text);
        if (!plan.CanCommit)
            throw new InvalidOperationException("預覽後資料已改變，請重新預覽。");
        var added = plan.Items.Where(i => i.Category == ImportCategory.新增).Select(i => i.Task).ToArray();
        foreach (var task in added)
        {
            task.Touch(nowUtc);
            db.Tasks.Add(task);
            await db.SaveChangesAsync(); // 逐筆寫入，編號才會依來源順序
            db.TaskEvents.Add(new()
            {
                TaskId = task.Id,
                Type = EventType,
                Client = TaskEvent.SystemClient,
                Version = task.Version,
                OccurredAtUtc = nowUtc,
                ChangesJson = Changes(task),
            });
        }
        await db.SaveChangesAsync();

        db.ChangeTracker.Clear();
        var stored = await db.Tasks.AsNoTracking().Where(t => t.SourceId != null).ToDictionaryAsync(t => t.SourceId!);
        if (added.Any(t => Changes(stored[t.SourceId!]) != Changes(t) || stored[t.SourceId!].CreatedAtUtc != t.CreatedAtUtc))
            throw new InvalidDataException("寫入後讀回的內容與來源不一致，已全部取消。");
        await transaction.CommitAsync();
        return added.Length;
    }

    // 匯入內容的歷程格式，同時作為日後比對的依據。
    static string Changes(TodoTask task) => JsonSerializer.Serialize(
        TaskService.Snapshot(task).Where(f => f.Value is not null).ToDictionary(f => f.Key, f => new FieldChange(null, f.Value)), TodoJson.Options);
}
