using System.Globalization;
using System.Security.Claims;
using NextCueX.Core;

namespace NextCueX.Host;

public static class TaskEndpoints
{
    // 註冊待辦的 REST 路徑。這裡只轉換輸入格式，規則一律由 TaskService 執行。
    public static void MapTasks(this IEndpointRouteBuilder app)
    {
        var read = app.MapGroup("/api").RequireAuthorization();
        var write = app.MapGroup("/api").RequireAuthorization(policy => policy.RequireRole(TokenAuthentication.WriteRole));

        read.MapGet("/tasks", (TaskService tasks, CancellationToken ct, string? q, string? project, string[]? status,
            string? dueFrom, string? dueTo, int page = 1, int pageSize = 50) =>
            tasks.SearchAsync(new(q, project, status?.Select(s => ParseName<TodoStatus>(s, "status")).ToArray(),
                ParseDate(dueFrom, "dueFrom"), ParseDate(dueTo, "dueTo"), page, pageSize), ct));
        read.MapGet("/tasks/{id:int}", (int id, TaskService tasks, CancellationToken ct) => tasks.GetAsync(id, ct));
        read.MapGet("/tasks/{id:int}/events", (int id, TaskService tasks, CancellationToken ct) => tasks.GetEventsAsync(id, ct));
        read.MapGet("/changes", (TaskService tasks, ClaimsPrincipal user, CancellationToken ct) => tasks.GetChangesAsync(user.Identity!.Name!, ct));
        read.MapGet("/summary", (TaskService tasks, CancellationToken ct, string? date, string range = "day") =>
            tasks.SummarizeAsync(ParseDate(date, "date"), range switch
            {
                "day" => SummaryRange.Day,
                "week" => SummaryRange.Week,
                _ => throw TodoException.Invalid("range 須為 day 或 week。"),
            }, ct));

        // 只供手機頁使用，MCP 不提供，AI 看到的內容才不會改變。
        read.MapGet("/workspace/tasks", (TaskService tasks, CancellationToken ct, string? view, int page = 1, int pageSize = 50) =>
            tasks.ListViewAsync(view switch
            {
                "review" => WorkspaceView.Review,
                "overdue" => WorkspaceView.Overdue,
                "projects" => WorkspaceView.Projects,
                _ => throw TodoException.Invalid("view 須為 review、overdue 或 projects。"),
            }, page, pageSize, ct));

        read.MapGet("/review", (TaskService tasks, CancellationToken ct, string? rule, string? project, int page = 1, int pageSize = 50) =>
            tasks.ReviewAsync(new(rule is null ? null : ParseName<ReviewRule>(rule, "rule"), project, page, pageSize), ct));

        write.MapPost("/tasks", async (CreateTask body, TaskService tasks, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var result = await tasks.CreateAsync(body, user.Identity!.Name!, ct);
            return Results.Created($"/api/tasks/{result.Task.Id}", result);
        });
        write.MapPatch("/tasks/{id:int}", (int id, UpdateTask body, TaskService tasks, ClaimsPrincipal user, CancellationToken ct) =>
            tasks.UpdateAsync(id, body, user.Identity!.Name!, ct));
        write.MapPost("/tasks/{id:int}/status", (int id, SetTaskStatus body, TaskService tasks, ClaimsPrincipal user, CancellationToken ct) =>
            tasks.SetStatusAsync(id, body, user.Identity!.Name!, ct));
    }

    // 只接受列舉名稱。Enum.TryParse 會接受任意數字，因此另外比對名稱。
    internal static T ParseName<T>(string text, string field) where T : struct, Enum =>
        Enum.GetNames<T>().Contains(text) ? Enum.Parse<T>(text) : throw TodoException.Invalid($"{field} 不是有效的值。");

    // 只接受 yyyy-MM-dd，避免依主機語系解讀成其他日期。
    internal static DateOnly? ParseDate(string? text, string field) =>
        text is null ? null
        : DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date
        : throw TodoException.Invalid($"{field} 須為 yyyy-MM-dd。");
}
