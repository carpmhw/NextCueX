using System.Globalization;
using System.Text.RegularExpressions;
using NextCueX.Core;

namespace NextCueX.Infrastructure;

/// <summary>解析 P0 試用的 TODO.md。規則與 trials/p0-markdown/check_todo.py 相同，另外檢查服務本身的限制。</summary>
public static partial class MarkdownTodo
{
    static readonly HashSet<string> Fields =
        ["id", "status", "created", "due", "dueAt", "priority", "project", "hint", "remind", "hintOn", "review", "completed"];

    // 解析整份檔案。無法辨識的行一律列為錯誤，略過會讓使用者誤以為內容已匯入。
    public static (IReadOnlyList<(int Line, TodoTask Task)> Tasks, IReadOnlyList<(int Line, string Reason)> Errors) Parse(string text)
    {
        var entries = new List<(int Line, Match Match, List<string> Notes)>();
        var tasks = new List<(int, TodoTask)>();
        var errors = new List<(int Line, string)>();
        var seen = new Dictionary<string, int>();
        var lines = text.TrimStart('\uFEFF').ReplaceLineEndings("\n").Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var (line, number) = (lines[index], index + 1);
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
                continue;
            if (TaskPattern().Match(line) is { Success: true } match)
                entries.Add((number, match, []));
            else if (NotePattern().Match(line) is { Success: true } note && entries.Count > 0)
                entries[^1].Notes.Add(note.Groups[1].Value);
            else
                errors.Add((number, "無法辨識，須為事項、縮排引言備註或 # 標題"));
        }
        foreach (var (number, match, notes) in entries)
        {
            var reasons = new List<string>();
            var fields = SplitFields(match.Groups[2].Value, reasons, out var title);
            if (fields.TryGetValue("id", out var id) && !seen.TryAdd(id, number))
                reasons.Add($"id={id} 與第 {seen[id]} 行重複");
            var task = Build(match.Groups[1].Value == "x", title, fields, string.Join('\n', notes.SkipWhile(string.IsNullOrWhiteSpace)).TrimEnd(), reasons);
            if (task is not null && reasons.Count == 0)
                tasks.Add((number, task));
            errors.AddRange(reasons.Select(reason => (number, reason)));
        }
        return (tasks, [.. errors.OrderBy(e => e.Line)]);
    }

    // 以未跳脫的直線切開標題與欄位。
    static Dictionary<string, string> SplitFields(string content, List<string> reasons, out string title)
    {
        var segments = SeparatorPattern().Split(content).Select(s => s.Trim().Replace(@"\|", "|")).ToArray();
        title = segments[0];
        var fields = new Dictionary<string, string>();
        foreach (var segment in segments.Skip(1))
        {
            var (key, value) = segment.IndexOf('=') is >= 0 and var at ? (segment[..at], segment[(at + 1)..]) : (segment, null);
            if (value is null || !Fields.Contains(key))
                reasons.Add($@"無法辨識的欄位「{segment}」，標題中的直線須跳脫為 \|");
            else if (value.Length == 0)
                reasons.Add($"{key} 為空，空欄位請直接省略");
            else if (!fields.TryAdd(key, value))
                reasons.Add($"{key} 重複出現");
        }
        return fields;
    }

    // 建立待辦。一次收集該行所有錯誤，讓使用者不必改一個、重跑一次；有錯誤時結果不可使用。
    static TodoTask? Build(bool isChecked, string title, Dictionary<string, string> fields, string notes, List<string> reasons)
    {
        // 規則錯誤轉成該行的原因，其餘欄位繼續檢查。
        T? Try<T>(Func<T> read)
        {
            try
            {
                return read();
            }
            catch (TodoException error)
            {
                reasons.Add(error.Message);
                return default;
            }
        }
        DateOnly? Date(string key) => !fields.TryGetValue(key, out var text) ? null
            : Try(() => LocalTime.CheckRange(DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date : throw TodoException.Invalid($"{key}={text} 無效，須為存在的 YYYY-MM-DD"), key));
        DateTime? Instant(string key) => Try(() => LocalTime.ParseInstant(fields.GetValueOrDefault(key), key));
        T? Name<T>(string key) where T : struct, Enum => !fields.TryGetValue(key, out var text) ? null
            : Enum.GetNames<T>().Contains(text) ? Enum.Parse<T>(text) : Try<T?>(() => throw TodoException.Invalid($"{key} 不可為 {text}"));

        foreach (var key in new[] { "id", "status", "created" }.Where(key => !fields.ContainsKey(key)))
            reasons.Add($"缺少 {key}");
        var checkedTitle = Try(() => TaskService.CheckTitle(title));
        var (status, priority) = (Name<TodoStatus>("status"), Name<TodoPriority>("priority"));
        var (created, due, review, hintOn) = (Date("created"), Date("due"), Date("review"), Date("hintOn"));
        var (dueAt, completed) = (Instant("dueAt"), Instant("completed"));
        var (hint, remind) = (fields.GetValueOrDefault("hint"), fields.GetValueOrDefault("remind"));

        if (fields.ContainsKey("due") && fields.ContainsKey("dueAt"))
            reasons.Add("due 與 dueAt 不可並存");
        if ((hint ?? remind) is not null && !fields.ContainsKey("hintOn"))
            reasons.Add("有 hint 或 remind 時須以 hintOn 記錄說話日期");
        if ((hint ?? remind) is null && fields.ContainsKey("hintOn"))
            reasons.Add("hintOn 須搭配 hint 或 remind");
        var done = status == TodoStatus.Done;
        if (isChecked != done)
            reasons.Add("勾選與 status 矛盾，只有 Done 使用 [x]");
        else if (done != fields.ContainsKey("completed"))
            reasons.Add("completed 與 status 矛盾，只有 Done 須有完成時間");
        if (status == TodoStatus.Someday && (fields.ContainsKey("due") || fields.ContainsKey("dueAt")))
            reasons.Add("Someday 不可有期限");
        if (reasons.Count > 0)
            return null;

        var task = new TodoTask
        {
            Title = checkedTitle!,
            Notes = notes.Length == 0 ? null : notes,
            Project = fields.GetValueOrDefault("project"),
            Priority = priority ?? TodoPriority.Normal,
            DateHint = hint,
            DateHintRecordedOn = hint is null ? null : hintOn,
            RemindHint = remind,
            RemindHintRecordedOn = remind is null ? null : hintOn,
            ReviewDate = review,
            SourceId = fields["id"],
            CreatedAtUtc = LocalTime.StartOfDayUtc(created!.Value, LocalTime.Default), // 來源只有日期，以當地零時表示
        };
        task.SetStatus(status!.Value, completed ?? default);
        task.SetDue(due, dueAt, LocalTime.Default);
        return task;
    }

    [GeneratedRegex(@"^- \[([ x])\] (.*)$")]
    private static partial Regex TaskPattern();

    [GeneratedRegex(@"^\s+> ?(.*)$")]
    private static partial Regex NotePattern();

    [GeneratedRegex(@"(?<!\\)\|")]
    private static partial Regex SeparatorPattern();
}
