using System.Text.Json;

namespace NextCueX.Core;

// 時間基準、單筆內容、歷程、近期異動與搜尋。
public sealed partial class TaskService
{
    // 提供換算日期的基準與新的請求識別碼。週一為一週起點，凌晨仍依日曆日計算。
    public TimeContext GetContext()
    {
        var (now, today) = LocalTime.Now(clock);
        var monday = MondayOf(today);
        return new(TimeZoneInfo.ConvertTime(new DateTimeOffset(now), LocalTime.Default), LocalTime.Default.Id, today, LocalTime.Weekday(today),
            new(monday, monday.AddDays(6)), new(monday.AddDays(7), monday.AddDays(13)), Guid.NewGuid().ToString());
    }

    // 當週的週一。換算日期與本週完成須採用相同的起點。
    static DateOnly MondayOf(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    // 讀取單筆，並附上目前版本供後續修改使用。
    public async Task<TaskResult> GetAsync(int id, CancellationToken ct)
    {
        var task = await store.FindAsync(id, ct) ?? throw NotFound(id);
        var (now, today) = LocalTime.Now(clock);
        return new(TaskView.From(task, now), today, LocalTime.Weekday(today));
    }

    // 列出單筆待辦的完整歷程，由舊到新。
    public async Task<EventList> GetEventsAsync(int id, CancellationToken ct)
    {
        _ = await store.FindAsync(id, ct) ?? throw NotFound(id);
        var events = await store.ListEventsAsync(id, ct);
        return new(id, [.. events.Select(e => new EventView(e.Id, e.Type, e.Client, e.Version, e.OccurredAtUtc,
            JsonSerializer.Deserialize<Dictionary<string, FieldChange>>(e.ChangesJson, TodoJson.Options)!))]);
    }

    // 列出一天內各待辦最後由誰異動。獨立於清單與摘要，不改變 AI 工具共用的回應內容。
    public async Task<ChangeList> GetChangesAsync(string client, CancellationToken ct)
    {
        var events = await store.ListLatestEventsAsync(LocalTime.Now(clock).Utc.AddDays(-1), ct);
        return new(client, [.. events.Select(e => new ChangeView(e.TaskId, e.Type, e.Client, e.OccurredAtUtc))]);
    }

    // 篩選並分頁。期限區間以服務時區的日期解讀。
    public async Task<TaskPage> SearchAsync(TaskQuery query, CancellationToken ct)
    {
        CheckPage(query.Page, query.PageSize);
        if (query.Keyword?.Contains('\0') == true)
            throw TodoException.Invalid("q 不可包含 NUL 字元。");
        if (query.DueFrom > query.DueTo)
            throw TodoException.Invalid("dueFrom 不可晚於 dueTo。");
        var (from, before) = LocalTime.RangeUtc(query.DueFrom, query.DueTo, "dueFrom", "dueTo");
        var (items, total) = await store.SearchAsync(query with { Keyword = Blank(query.Keyword), Project = Blank(query.Project) },
            from, before, ct);
        var (now, today) = LocalTime.Now(clock);
        return new([.. items.Select(i => TaskView.From(i, now))], total, query.Page, query.PageSize, today, LocalTime.Weekday(today));
    }

    // 依單一條件列出未結束的待辦，不受摘要每筆只歸一組的限制。篩選與顯示使用同一時刻，跨越界線時才不會互相矛盾。
    public async Task<TaskPage> ListViewAsync(WorkspaceView view, int page, int pageSize, CancellationToken ct)
    {
        CheckPage(page, pageSize);
        var (now, today) = LocalTime.Now(clock);
        var (items, total) = await store.ListViewAsync(view, now, today, page, pageSize, ct);
        return new([.. items.Select(i => TaskView.From(i, now))], total, page, pageSize, today, LocalTime.Weekday(today));
    }

    // 清單與回顧共用的分頁界線。上限避免位移量溢位。
    static void CheckPage(int page, int pageSize)
    {
        if (page is < 1 or > 1_000_000 || pageSize is < 1 or > 100)
            throw TodoException.Invalid("page 須為 1 至 1000000，pageSize 須為 1 至 100。");
    }
}
