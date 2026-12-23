using System.Text.Json;

namespace Todo.Core;

// 必填欄位也宣告為可空，讓缺漏時由 TaskService 回報欄位名稱，而不是籠統的 JSON 錯誤。

public sealed record CreateTask(
    string? RequestId, string? Title, string? Notes = null, string? Project = null,
    TodoStatus? Status = null, TodoPriority? Priority = null,
    DateOnly? DueDate = null, string? DueAt = null, string? TimeZone = null,
    string? DateHint = null, DateOnly? DateHintRecordedOn = null,
    string? RemindHint = null, DateOnly? RemindHintRecordedOn = null, DateOnly? ReviewDate = null);

public sealed record UpdateTask(string? RequestId, int? ExpectedVersion, JsonElement? Patch = null, string[]? ClearFields = null);

public sealed record SetTaskStatus(string? RequestId, int? ExpectedVersion, TodoStatus? Status);

/// <summary>局部修改的內容，null 一律代表未提供。</summary>
public sealed record TaskPatch(
    string? Title = null, string? Notes = null, string? Project = null, TodoPriority? Priority = null,
    DateOnly? DueDate = null, string? DueAt = null, string? TimeZone = null,
    string? DateHint = null, DateOnly? DateHintRecordedOn = null,
    string? RemindHint = null, DateOnly? RemindHintRecordedOn = null, DateOnly? ReviewDate = null)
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
