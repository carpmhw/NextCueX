using NextCueX.Core;

namespace NextCueX.Host;

public static class ReminderEndpoints
{
    // 註冊提醒與投遞紀錄的 REST 路徑，規則由 ReminderService 執行。
    public static void MapReminders(this IEndpointRouteBuilder app)
    {
        var read = app.MapGroup("/api").RequireAuthorization();
        var write = app.MapGroup("/api").RequireAuthorization(policy => policy.RequireRole(TokenAuthentication.WriteRole));

        read.MapGet("/reminders", (ReminderService reminders, CancellationToken ct, int? taskId, string[]? status,
            string? from, string? to, int page = 1, int pageSize = 50) =>
            reminders.SearchAsync(new(taskId, status?.Select(s => TaskEndpoints.ParseName<ReminderStatus>(s, "status")).ToArray(),
                TaskEndpoints.ParseDate(from, "from"), TaskEndpoints.ParseDate(to, "to"), page, pageSize), ct));
        read.MapGet("/deliveries", (ReminderService reminders, CancellationToken ct, string[]? status, string? from, string? to) =>
            reminders.ListDeliveriesAsync(status?.Select(s => TaskEndpoints.ParseName<DeliveryStatus>(s, "status")).ToArray(),
                TaskEndpoints.ParseDate(from, "from"), TaskEndpoints.ParseDate(to, "to"), ct));

        write.MapPost("/reminders", async (CreateReminder body, ReminderService reminders, CancellationToken ct) =>
        {
            var result = await reminders.CreateAsync(body, ct);
            return Results.Created($"/api/reminders?taskId={result.Reminder.TaskId}", result);
        });
        write.MapPatch("/reminders/{id:int}", (int id, UpdateReminder body, ReminderService reminders, CancellationToken ct) =>
            reminders.UpdateAsync(id, body, ct));
    }
}
