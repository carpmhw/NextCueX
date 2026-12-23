using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace NextCueX.Core;

/// <summary>待辦的所有命令與查詢。REST 與後續的 MCP 都直接呼叫，規則不可寫在外層。</summary>
public sealed class TaskService(ITaskStore store, TimeProvider clock)
{
    static readonly string[] Clearable = ["due", "reviewDate", "dateHint", "remindHint", "notes", "project"];

    // 新增待辦。同名事項只提示，不合併，是否重複由使用者決定。
    public Task<WriteResult> CreateAsync(CreateTask command, string client, CancellationToken ct) =>
        WriteAsync(command.RequestId, "create", null, command, client, async (session, now) =>
        {
            if (command.Status is TodoStatus.Done or TodoStatus.Cancelled)
                throw TodoException.Invalid("新增時 status 不可為 Done 或 Cancelled。");
            var zone = command.TimeZone is null ? LocalTime.Default : LocalTime.FindZone(command.TimeZone);
            var task = new TodoTask
            {
                Title = CheckTitle(command.Title),
                Notes = Blank(command.Notes),
                Project = Blank(command.Project),
                Priority = command.Priority ?? TodoPriority.Normal,
                ReviewDate = LocalTime.CheckRange(command.ReviewDate, "reviewDate"),
                CreatedAtUtc = now,
            };
            var today = LocalTime.DateIn(now, zone);
            task.DateHint = Blank(command.DateHint);
            task.DateHintRecordedOn = HintDate(task.DateHint, command.DateHintRecordedOn, null, today, "dateHintRecordedOn");
            task.RemindHint = Blank(command.RemindHint);
            task.RemindHintRecordedOn = HintDate(task.RemindHint, command.RemindHintRecordedOn, null, today, "remindHintRecordedOn");
            task.SetStatus(command.Status ?? TodoStatus.Inbox, now);
            SetDue(task, command.DueDate, command.DueAt, zone);

            var duplicates = await session.FindOpenByTitleAsync(task.Title, now.AddMinutes(-10), ct);
            return (task, "Created", [], duplicates);
        }, ct);

    // 局部修改。狀態不在此處變更。
    public Task<WriteResult> UpdateAsync(int id, UpdateTask command, string client, CancellationToken ct)
    {
        var patch = command.Patch is { ValueKind: not JsonValueKind.Null } json ? TaskPatch.Parse(json) : new TaskPatch();
        var clear = (command.ClearFields ?? []).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (clear.Except(Clearable).Any())
            throw TodoException.Invalid($"clearFields 只可包含 {string.Join("、", Clearable)}。");
        if (clear.Length == 0 && patch == new TaskPatch())
            throw TodoException.Invalid("patch 與 clearFields 沒有任何變更。");
        foreach (var (field, provided) in new[]
        {
            ("due", patch.DueDate is not null || patch.DueAt is not null),
            ("reviewDate", patch.ReviewDate is not null),
            ("dateHint", patch.DateHint is not null),
            ("remindHint", patch.RemindHint is not null),
            ("notes", patch.Notes is not null),
            ("project", patch.Project is not null),
        })
        {
            if (provided && clear.Contains(field))
                throw TodoException.Invalid($"{field} 不可同時設定與清除。");
        }

        var content = new { command.ExpectedVersion, patch, clear };
        return WriteAsync(command.RequestId, "update", id, content, client, async (session, now) =>
        {
            var task = await FindForUpdateAsync(session, id, command.ExpectedVersion, ct);
            var before = Snapshot(task);
            if (patch.Title is not null)
                task.Title = CheckTitle(patch.Title);
            task.Notes = clear.Contains("notes") ? null : NotBlank(patch.Notes, "notes") ?? task.Notes;
            task.Project = clear.Contains("project") ? null : NotBlank(patch.Project, "project") ?? task.Project;
            task.Priority = patch.Priority ?? task.Priority;
            task.ReviewDate = clear.Contains("reviewDate") ? null : LocalTime.CheckRange(patch.ReviewDate, "reviewDate") ?? task.ReviewDate;

            var zone = LocalTime.FindZone(patch.TimeZone ?? task.TimeZone);
            if (clear.Contains("due"))
                task.SetDue(null, null, zone);
            else if (patch.DueDate is not null || patch.DueAt is not null)
                SetDue(task, patch.DueDate, patch.DueAt, zone);
            else
                task.SetDue(task.DueDate, task.DueAtUtc, zone);

            // 有新的原話才更新說話日，否則「下個月」會被重新解讀成錯誤的月份。
            var today = LocalTime.DateIn(now, zone);
            task.DateHint = clear.Contains("dateHint") ? null : NotBlank(patch.DateHint, "dateHint") ?? task.DateHint;
            task.DateHintRecordedOn = HintDate(task.DateHint, patch.DateHintRecordedOn,
                patch.DateHint is null ? task.DateHintRecordedOn : null, today, "dateHintRecordedOn");
            task.RemindHint = clear.Contains("remindHint") ? null : NotBlank(patch.RemindHint, "remindHint") ?? task.RemindHint;
            task.RemindHintRecordedOn = HintDate(task.RemindHint, patch.RemindHintRecordedOn,
                patch.RemindHint is null ? task.RemindHintRecordedOn : null, today, "remindHintRecordedOn");
            return (task, "Updated", before, []);
        }, ct);
    }

    // 變更狀態，包含完成、取消與重開。
    public Task<WriteResult> SetStatusAsync(int id, SetTaskStatus command, string client, CancellationToken ct)
    {
        var status = command.Status ?? throw TodoException.Invalid("缺少 status。");
        var content = new { command.ExpectedVersion, status };
        return WriteAsync(command.RequestId, "status", id, content, client, async (session, now) =>
        {
            var task = await FindForUpdateAsync(session, id, command.ExpectedVersion, ct);
            var before = Snapshot(task);
            task.SetStatus(status, now);
            return (task, "StatusChanged", before, []);
        }, ct);
    }

    // 提供換算日期的基準與新的請求識別碼。週一為一週起點，凌晨仍依日曆日計算。
    public TimeContext GetContext()
    {
        var (now, today) = Now();
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        return new(TimeZoneInfo.ConvertTime(new DateTimeOffset(now), LocalTime.Default), LocalTime.Default.Id, today, LocalTime.Weekday(today),
            new(monday, monday.AddDays(6)), new(monday.AddDays(7), monday.AddDays(13)), Guid.NewGuid().ToString());
    }

    // 讀取單筆，並附上目前版本供後續修改使用。
    public async Task<TaskResult> GetAsync(int id, CancellationToken ct)
    {
        var task = await store.FindAsync(id, ct) ?? throw NotFound(id);
        var (now, today) = Now();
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

    // 篩選並分頁。期限區間以服務時區的日期解讀。
    public async Task<TaskPage> SearchAsync(TaskQuery query, CancellationToken ct)
    {
        if (query.Page is < 1 or > 1_000_000 || query.PageSize is < 1 or > 100)
            throw TodoException.Invalid("page 須為 1 至 1000000，pageSize 須為 1 至 100。");
        if (query.Keyword?.Contains('\0') == true)
            throw TodoException.Invalid("q 不可包含 NUL 字元。");
        if (query.DueFrom > query.DueTo)
            throw TodoException.Invalid("dueFrom 不可晚於 dueTo。");
        var from = LocalTime.CheckRange(query.DueFrom, "dueFrom");
        var to = LocalTime.CheckRange(query.DueTo, "dueTo");
        var (items, total) = await store.SearchAsync(query with { Keyword = Blank(query.Keyword), Project = Blank(query.Project) },
            from is { } f ? LocalTime.StartOfDayUtc(f, LocalTime.Default) : null,
            to is { } t ? LocalTime.StartOfDayUtc(t.AddDays(1), LocalTime.Default) : null, ct);
        var (now, today) = Now();
        return new([.. items.Select(i => TaskView.From(i, now))], total, query.Page, query.PageSize, today, LocalTime.Weekday(today));
    }

    // 產生日或週摘要。每筆只歸入第一個符合的分組，避免重複計數。
    public async Task<SummaryView> SummarizeAsync(DateOnly? date, SummaryRange range, CancellationToken ct)
    {
        var (now, today) = Now();
        var from = LocalTime.CheckRange(date, "date") ?? today;
        var to = range == SummaryRange.Week ? from.AddDays((7 - (int)from.DayOfWeek) % 7) : from;
        // 查詢未來日期時，以該日開始的時刻判斷逾期，否則今天到該日之間到期的事項會無組可歸。
        var asOf = from > today ? LocalTime.StartOfDayUtc(from, LocalTime.Default) : now;

        // 回傳分組索引，不列入摘要者為 null。
        int? GroupOf(TodoTask task)
        {
            var dueDay = task.DueDate ?? (task.DueAtUtc is { } at ? LocalTime.DateIn(at, LocalTime.Default) : null);
            if (dueDay > to)
                return null;
            if (task.Status == TodoStatus.Waiting)
                return 0;
            if (task.IsOverdueAt(asOf))
                return 1;
            if (dueDay is not null)
                return 2;
            if (task.Status == TodoStatus.InProgress)
                return 3;
            if (task.ReviewDate <= to)
                return 4;
            return task.Status is TodoStatus.Inbox or TodoStatus.Todo && task.ReviewDate is null ? 5 : null;
        }

        var tasks = (await store.ListOpenAsync(ct)).ToLookup(GroupOf);
        (string Key, string Label)[] groups =
            [("waiting", "等待中"), ("overdue", "逾期"), ("dueInPeriod", "期間內到期"), ("inProgress", "進行中"), ("review", "待回顧"), ("noDue", "無期限")];
        return new(from, to, today, LocalTime.Weekday(today), [.. groups.Select((group, index) =>
        {
            var items = tasks[index]
                .OrderByDescending(t => t.Priority)
                .ThenBy(t => t.DueOrderUtc ?? DateTime.MaxValue)
                .ThenBy(t => t.Id)
                .Select(t => TaskView.From(t, asOf)).ToArray();
            return new SummaryGroup(group.Key, group.Label, items.Length, items);
        })]);
    }

    // 所有寫入的共同流程：先處理重送，再執行異動，最後將待辦、事件與請求結果一起提交。
    // 重送必須早於版本檢查，否則成功後的重試會變成版本衝突。
    async Task<WriteResult> WriteAsync(string? requestId, string operation, int? targetId, object content, string client,
        Func<IWriteSession, DateTime, Task<(TodoTask Task, string Event, Dictionary<string, string?> Before, IReadOnlyList<int> Duplicates)>> apply,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 200)
            throw TodoException.Invalid("requestId 為必填，最多 200 字元。");
        var hash = Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { operation, targetId, content }, TodoJson.Options)));

        await using var session = await store.BeginWriteAsync(ct);
        if (await session.FindRequestAsync(requestId, ct) is { } previous)
        {
            return previous.ContentHash == hash
                ? JsonSerializer.Deserialize<WriteResult>(previous.ResponseJson, TodoJson.Options)!
                : throw new TodoException(TodoErrorKind.Conflict, "REQUEST_ID_REUSED", "此 requestId 已用於不同內容的請求。");
        }

        var (now, today) = Now();
        var (task, eventType, before, duplicates) = await apply(session, now);
        task.Touch(now);
        await session.SaveTaskAsync(task, ct);

        var after = Snapshot(task);
        var changes = after.Where(f => f.Value != before.GetValueOrDefault(f.Key))
            .ToDictionary(f => f.Key, f => new FieldChange(before.GetValueOrDefault(f.Key), f.Value));
        var result = new WriteResult(TaskView.From(task, now), today, LocalTime.Weekday(today), duplicates,
            task.IsOverdueAt(now) ? ["DUE_IN_PAST"] : []);
        await session.CommitAsync(
            new TaskEvent
            {
                TaskId = task.Id,
                Type = eventType,
                Client = client,
                Version = task.Version,
                OccurredAtUtc = now,
                ChangesJson = JsonSerializer.Serialize(changes, TodoJson.Options),
            },
            new RequestRecord
            {
                RequestId = requestId,
                ContentHash = hash,
                ResponseJson = JsonSerializer.Serialize(result, TodoJson.Options),
                CreatedAtUtc = now,
            }, ct);
        return result;
    }

    // 取得要修改的待辦並比對版本。
    static async Task<TodoTask> FindForUpdateAsync(IWriteSession session, int id, int? expectedVersion, CancellationToken ct)
    {
        if (expectedVersion is null)
            throw TodoException.Invalid("缺少 expectedVersion。");
        var task = await session.FindTaskAsync(id, ct) ?? throw NotFound(id);
        return task.Version == expectedVersion
            ? task
            : throw new TodoException(TodoErrorKind.Conflict, "VERSION_CONFLICT", $"目前版本為 {task.Version}，請重新讀取後再修改。");
    }

    // 目前時刻與服務時區的日期。截到整秒，讓首次回應與日後讀取的內容一致。
    (DateTime Utc, DateOnly Today) Now()
    {
        var utc = clock.GetUtcNow().UtcDateTime;
        utc = utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerSecond));
        return (utc, LocalTime.DateIn(utc, LocalTime.Default));
    }

    // 驗證並設定期限。
    static void SetDue(TodoTask task, DateOnly? date, string? at, TimeZoneInfo zone)
    {
        if (date is not null && at is not null)
            throw TodoException.Invalid("dueDate 與 dueAt 不可同時提供。");
        task.SetDue(LocalTime.CheckRange(date, "dueDate"), LocalTime.ParseInstant(at, "dueAt"), zone);
    }

    // 決定一則原話的說話日，依序採用指定值、既有值、今天。沒有原話時不留日期，也不接受指定。
    static DateOnly? HintDate(string? hint, DateOnly? provided, DateOnly? existing, DateOnly today, string field)
    {
        if (hint is null)
            return provided is null ? null : throw TodoException.Invalid($"{field} 須搭配對應的原話。");
        return LocalTime.CheckRange(provided, field) ?? existing ?? today;
    }

    // 驗證標題。以可見字元計算，一個表情符號算一字。
    public static string CheckTitle(string? title)
    {
        var text = title?.Trim() ?? "";
        return new StringInfo(text).LengthInTextElements is >= 1 and <= 200
            ? text
            : throw TodoException.Invalid("title 去空白後須為 1 至 200 字。");
    }

    // 選填文字的空白視為未提供，避免存入看似有值的空字串。
    static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    // 修改時不接受空白，避免與 clearFields 形成兩種清除方式。
    static string? NotBlank(string? text, string field) =>
        text is null ? null : Blank(text) ?? throw TodoException.Invalid($"{field} 不可為空白，要清除請使用 clearFields。");

    // 歷程要比對的欄位。版本與更新時間已在事件本身，不重複記錄。
    public static Dictionary<string, string?> Snapshot(TodoTask task) => new()
    {
        ["title"] = task.Title,
        ["notes"] = task.Notes,
        ["project"] = task.Project,
        ["status"] = task.Status.ToString(),
        ["priority"] = task.Priority.ToString(),
        ["dueDate"] = task.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ["dueAtUtc"] = Utc(task.DueAtUtc),
        ["timeZone"] = task.TimeZone,
        ["dateHint"] = task.DateHint,
        ["remindHint"] = task.RemindHint,
        ["dateHintRecordedOn"] = task.DateHintRecordedOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ["remindHintRecordedOn"] = task.RemindHintRecordedOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ["reviewDate"] = task.ReviewDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ["completedAtUtc"] = Utc(task.CompletedAtUtc),
    };

    // 歷程中的時間使用與資料庫相同的格式，方便直接對照。
    static string? Utc(DateTime? value) => value?.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    // 查無待辦的錯誤，讀取與寫入共用同一代碼。
    static TodoException NotFound(int id) => new(TodoErrorKind.NotFound, "TASK_NOT_FOUND", $"找不到編號 {id} 的待辦。");
}
