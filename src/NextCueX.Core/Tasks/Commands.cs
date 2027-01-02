using System.ComponentModel;
using System.Text.Json;

namespace NextCueX.Core;

// 必填欄位也宣告為可空，讓缺漏時由 TaskService 回報欄位名稱，而不是籠統的 JSON 錯誤。

public sealed record CreateTask(
    string? RequestId, string? Title, string? Notes = null, string? Project = null,
    TodoStatus? Status = null, TodoPriority? Priority = null,
    DateOnly? DueDate = null, string? DueAt = null, string? TimeZone = null,
    string? DateHint = null, DateOnly? DateHintRecordedOn = null,
    string? RemindHint = null, DateOnly? RemindHintRecordedOn = null, DateOnly? ReviewDate = null);

public sealed record UpdateTask(string? RequestId, int? ExpectedVersion, JsonElement? Patch = null, string[]? ClearFields = null);

public sealed record SetTaskStatus(string? RequestId, int? ExpectedVersion, TodoStatus? Status);

/// <summary>欄位說明。新增與修改的工具結構共用，避免兩處寫法不一致。</summary>
public static class FieldHelp
{
    public const string Title = "標題，1 至 200 字。只寫要做的事，不要混入日期或狀態。";
    public const string Notes = "備註。";
    public const string Project = "專案或分類名稱。";
    public const string Priority = "優先級，預設 Normal。使用者沒提到就不要設定。";
    public const string DueDate = "只有日期的期限，格式 yyyy-MM-dd。沒說幾點就用這個，不可自行補時刻。與 dueAt 擇一。";
    public const string DueAt = "有明確時刻的期限，須含時差，例如 2026-12-23T09:00:00+08:00。與 dueDate 擇一。";
    public const string TimeZone = "IANA 時區，預設 Asia/Taipei。使用者沒提到就不要設定。";
    public const string DateHint = "無法換算成確切日期的時間原話，例如「下個月」「過陣子」。有這個欄位時不設期限。";
    public const string DateHintRecordedOn = "使用者說出 dateHint 的當地日期，預設今天。通常不必提供。";
    public const string RemindHint = "提醒要求的原話，例如「明早八點提醒我」。只保存文字，不會因此送出通知，有 create_reminder 工具時不要使用。";
    public const string RemindHintRecordedOn = "使用者說出 remindHint 的當地日期，預設今天。通常不必提供。";
    public const string ReviewDate = "重新浮現在摘要的日期，格式 yyyy-MM-dd。不是期限，不會造成逾期。";
}

/// <summary>局部修改的內容，null 一律代表未提供。</summary>
public sealed record TaskPatch(
    [property: Description(FieldHelp.Title)] string? Title = null,
    [property: Description(FieldHelp.Notes)] string? Notes = null,
    [property: Description(FieldHelp.Project)] string? Project = null,
    [property: Description(FieldHelp.Priority)] TodoPriority? Priority = null,
    [property: Description(FieldHelp.DueDate)] DateOnly? DueDate = null,
    [property: Description(FieldHelp.DueAt)] string? DueAt = null,
    [property: Description(FieldHelp.TimeZone)] string? TimeZone = null,
    [property: Description(FieldHelp.DateHint)] string? DateHint = null,
    [property: Description(FieldHelp.DateHintRecordedOn)] DateOnly? DateHintRecordedOn = null,
    [property: Description(FieldHelp.RemindHint)] string? RemindHint = null,
    [property: Description(FieldHelp.RemindHintRecordedOn)] DateOnly? RemindHintRecordedOn = null,
    [property: Description(FieldHelp.ReviewDate)] DateOnly? ReviewDate = null)
{
    // 由原始 JSON 解析。反序列化後無法分辨「傳入 null」與「未提供」，因此必須先檢查。
    public static TaskPatch Parse(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object)
            throw TodoException.Invalid("patch 須為物件。");
        try
        {
            foreach (var field in json.EnumerateObject())
            {
                if (field.NameEquals("status"))
                    throw TodoException.Invalid("patch 不可包含 status，請使用狀態操作。");
                if (field.Value.ValueKind == JsonValueKind.Null)
                    throw TodoException.Invalid("patch 的欄位不可為 null，要清除欄位請使用 clearFields。");
            }
            return json.Deserialize<TaskPatch>(TodoJson.Options)!;
        }
        catch (JsonException error)
        {
            throw TodoJson.ToTodoException(error);
        }
        catch (InvalidOperationException)
        {
            // 欄位名稱含不成對的代理字元時，JsonElement 會在讀取名稱時才拋出此例外。
            throw TodoException.Invalid("patch 含有無法解碼的文字。");
        }
    }
}

public sealed record TaskQuery(
    string? Keyword = null, string? Project = null, IReadOnlyList<TodoStatus>? Statuses = null,
    DateOnly? DueFrom = null, DateOnly? DueTo = null, int Page = 1, int PageSize = 50);

public enum SummaryRange { Day, Week }

/// <summary>手機頁的獨立檢視，只含未結束的待辦。與摘要不同，同一筆可以同時出現在多個檢視。</summary>
public enum WorkspaceView { Review, Overdue, Projects }

/// <summary>回顧規則。每次只查一項，同一筆可由多項規則分別找到。</summary>
public enum ReviewRule { Stale, Waiting, Inbox, Hints, NoDue, DueWithoutReminder, CompletedThisWeek, Project }

public sealed record ReviewQuery(ReviewRule? Rule, string? Project = null, int Page = 1, int PageSize = 50);
