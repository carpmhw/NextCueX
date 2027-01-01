using System.Globalization;
using System.Text.Json;

namespace NextCueX.Core;

/// <summary>待辦的所有命令與查詢。REST 與後續的 MCP 都直接呼叫，規則不可寫在外層。</summary>
public sealed partial class TaskService(ITaskStore store, NotificationState notifications, TimeProvider clock)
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

    // 待辦寫入的共同流程：套用異動、更新版本，並產生歷程。
    Task<WriteResult> WriteAsync(string? requestId, string operation, int? targetId, object content, string client,
        Func<IWriteSession, DateTime, Task<(TodoTask Task, string Event, Dictionary<string, string?> Before, IReadOnlyList<int> Duplicates)>> apply,
        CancellationToken ct) =>
        store.WriteOnceAsync(clock, requestId, operation, targetId, content, async (session, now, today) =>
        {
            var (task, eventType, before, duplicates) = await apply(session, now);
            task.Touch(now);
            await session.SaveTaskAsync(task, ct);

            // 結束後不該再響，重開也不恢復。結果未知的提醒可能已送達，保留原狀態，只停止重試。
            var stopped = task.IsClosed ? await session.ListPendingRemindersAsync(task.Id, ct) : [];
            foreach (var reminder in stopped)
                reminder.Cancel(now);
            foreach (var delivery in task.IsClosed ? await session.ListOpenDeliveriesAsync(task.Id, ct) : [])
                delivery.Stop();

            var after = Snapshot(task);
            var changes = after.Where(f => f.Value != before.GetValueOrDefault(f.Key))
                .ToDictionary(f => f.Key, f => new FieldChange(before.GetValueOrDefault(f.Key), f.Value));
            var result = new WriteResult(TaskView.From(task, now), today, LocalTime.Weekday(today), duplicates,
                task.IsOverdueAt(now) ? ["DUE_IN_PAST"] : [], stopped.Count > 0 ? [.. stopped.Select(r => r.Id)] : null);
            return (result, new TaskEvent
            {
                TaskId = task.Id,
                Type = eventType,
                Client = client,
                Version = task.Version,
                OccurredAtUtc = now,
                ChangesJson = JsonSerializer.Serialize(changes, TodoJson.Options),
            });
        }, ct);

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
    public static TodoException NotFound(int id) => new(TodoErrorKind.NotFound, "TASK_NOT_FOUND", $"找不到編號 {id} 的待辦。");
}
