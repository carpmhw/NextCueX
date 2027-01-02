using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using NextCueX.Core;
using NextCueX.Infrastructure;

namespace NextCueX.Host;

public sealed record LoginRequest(string? Password);
public sealed record SetupRequest(string? Code, string? Password);
public sealed record PasswordRequest(string? CurrentPassword, string? NewPassword);

/// <summary>目前的登入狀態。CsrfToken 綁定身分，登入或登出後須重新取得。SetupRequired 代表還沒有管理員，須先完成首次設定。</summary>
public sealed record SessionView(bool SignedIn, string CsrfToken, bool LoginAvailable, bool SetupRequired);

/// <summary>投遞的查詢條件。沒有指定日期時為近七日，全部期間須以 all 明確要求。</summary>
public sealed record DeliveryQuery(string? From, string? To, string? Kind, string? Status, string? Failure, bool All = false, int Page = 1)
{
    // 檢查並轉成查詢範圍。
    public DeliveryFilter ToFilter(DateOnly today)
    {
        var (from, to) = (TaskEndpoints.ParseDate(From, "from"), TaskEndpoints.ParseDate(To, "to"));
        if (All && (from ?? to) is not null)
            throw TodoException.Invalid("all 不可與 from、to 一起使用。");
        if (!All && from is null && to is null)
            (from, to) = (today.AddDays(-6), today);
        return new(from, to, Kind is null ? null : TaskEndpoints.ParseName<DeliveryKind>(Kind, "kind"),
            Status is null ? null : TaskEndpoints.ParseName<DeliveryStatus>(Status, "status"),
            Failure is null ? null : TaskEndpoints.ParseName<SendFailure>(Failure, "failure"));
    }
}

public static class AdminEndpoints
{
    // 註冊管理 API。規則由 ClientService 與 NotificationService 執行，這裡只處理登入與輸入格式。
    public static void MapAdmin(this IEndpointRouteBuilder app)
    {
        var open = app.MapGroup(AdminPortal.Path + "/api").WithMetadata(new RequestSizeLimitAttribute(64 * 1024));
        var admin = open.MapGroup("").RequireAuthorization(
            new AuthorizationPolicyBuilder(AdminSessions.SchemeName).RequireAuthenticatedUser().Build());

        open.MapGet("/session", (HttpContext context, IAntiforgery antiforgery, ClientOptions options, AdminSetup setup) =>
            new SessionView(context.User.Identity?.IsAuthenticated == true, antiforgery.GetAndStoreTokens(context).RequestToken!, options.LoginAvailable, setup.Required));
        open.MapPost("/login", LoginAsync);
        open.MapPost("/setup", SetupAsync);
        admin.MapPost("/logout", async (HttpContext context, ClientService clients) =>
        {
            await context.SignOutAsync(AdminSessions.SchemeName);
            await clients.RecordAsync(AuditAction.Logout, AuditEntry.Admin, AuditEntry.Succeeded);
            return Results.NoContent();
        });
        admin.MapPost("/password", ChangePasswordAsync);

        admin.MapGet("/overview", (AdminOverview overview, CancellationToken ct) => overview.GetAsync(ct));
        admin.MapGet("/clients", (ClientService clients, CancellationToken ct) => clients.ListAsync(ct));
        admin.MapPost("/clients", async (CreateClient body, ClientService clients, CancellationToken ct) =>
        {
            var result = await clients.CreateAsync(body, ct);
            return Results.Created($"{AdminPortal.Path}/api/clients/{result.Client.Id}", result);
        });
        admin.MapPatch("/clients/{id:int}", (int id, UpdateClient body, ClientService clients, CancellationToken ct) => clients.UpdateAsync(id, body, ct));
        admin.MapPost("/clients/{id:int}/enabled", (int id, SetClientEnabled body, ClientService clients, CancellationToken ct) => clients.SetEnabledAsync(id, body, ct));
        admin.MapPost("/clients/{id:int}/token", (int id, ResetClientToken body, ClientService clients, CancellationToken ct) => clients.ResetTokenAsync(id, body, ct));
        admin.MapDelete("/clients/{id:int}", (int id, [FromBody] ConfirmClient body, ClientService clients, CancellationToken ct) => clients.DeleteAsync(id, body, ct));
        admin.MapGet("/notifications", (NotificationService notifications, CancellationToken ct) => notifications.GetAsync(ct));
        admin.MapPatch("/notifications", (UpdateNotifications body, NotificationService notifications, CancellationToken ct) => notifications.UpdateAsync(body, ct));
        admin.MapPost("/notifications/connection-test", (TestNotifications body, HttpContext context, AdminAttempts attempts, NotificationService notifications, CancellationToken ct) =>
            TestAsync(context, attempts, AuditAction.TestNotificationConnection, () => notifications.TestConnectionAsync(body, ct)));
        admin.MapPost("/notifications/test-message", (TestNotifications body, HttpContext context, AdminAttempts attempts, NotificationService notifications, CancellationToken ct) =>
            TestAsync(context, attempts, AuditAction.SendTestNotification, () => notifications.SendTestAsync(body, ct)));
        admin.MapGet("/summaries", (NotificationService notifications, CancellationToken ct) => notifications.GetSummariesAsync(ct));
        admin.MapPatch("/summaries", (UpdateSummaries body, NotificationService notifications, CancellationToken ct) => notifications.UpdateSummariesAsync(body, ct));
        admin.MapGet("/summaries/next", (SummarySchedule schedule, TimeProvider clock, CancellationToken ct) => schedule.GetNextSummariesAsync(LocalTime.Now(clock).Utc, ct));
        admin.MapGet("/summaries/{kind}/preview", (string kind, NotificationService notifications, CancellationToken ct) =>
            notifications.PreviewSummaryAsync(TaskEndpoints.ParseName<DeliveryKind>(kind, "kind"), ct));
        admin.MapPost("/summaries/test-message", (TestSummary body, HttpContext context, AdminAttempts attempts, NotificationService notifications, CancellationToken ct) =>
            TestAsync(context, attempts, AuditAction.SendTestSummary, () => notifications.SendSummaryTestAsync(body, ct)));
        admin.MapGet("/deliveries", ([AsParameters] DeliveryQuery query, DeliveryDiagnostics deliveries, TimeProvider clock, CancellationToken ct) =>
        {
            var (now, today) = LocalTime.Now(clock);
            return deliveries.ListAsync(now, query.ToFilter(today), query.Page, ct);
        });
        admin.MapGet("/deliveries/stats", ([AsParameters] DeliveryQuery query, DeliveryDiagnostics deliveries, TimeProvider clock, CancellationToken ct) =>
        {
            var (now, today) = LocalTime.Now(clock);
            return deliveries.GetDeliveryStatsAsync(now, query.ToFilter(today), ct);
        });
        admin.MapGet("/deliveries/{id:int}/attempts", async (int id, DeliveryDiagnostics deliveries, CancellationToken ct) =>
            new { items = await deliveries.ListAttemptsAsync(id, ct) });
        admin.MapGet("/audit", async (ClientService clients, CancellationToken ct, int? before, int limit = 50) =>
            new { items = await clients.ListAuditAsync(before, limit, ct) });
    }

    // 登入。先寫入紀錄再建立工作階段，無法記錄時就不放行。
    static async Task<IResult> LoginAsync(LoginRequest body, HttpContext context, AdminAccount account, AdminAttempts attempts, ClientService clients)
    {
        if (!attempts.TryAcquire(context, AuditAction.Login))
            return TooManyAttempts(context);
        var admin = await account.CheckAsync(body.Password);
        await clients.RecordAsync(AuditAction.Login, AuditEntry.Admin, admin is not null ? AuditEntry.Succeeded : "LOGIN_FAILED");
        if (admin is null)
            throw new TodoException(TodoErrorKind.Validation, "LOGIN_FAILED", "密碼不正確。");
        await AdminSessionSetup.SignInAsync(context, admin); // 沿用驗證當時的安全戳，期間若已改密，這個工作階段隨即無效
        return Results.NoContent();
    }

    // 首次建立管理員並直接登入。帳號與紀錄一起提交，無法記錄時就不建立。
    static async Task<IResult> SetupAsync(SetupRequest body, HttpContext context, AdminSetup setup, AdminAccount account,
        AdminAttempts attempts, ClientService clients, NextCueXDbContext db)
    {
        if (!attempts.TryAcquire(context, AuditAction.Initialize))
            return TooManyAttempts(context);
        try
        {
            IdentityUser admin = null!;
            await setup.CompleteAsync(body.Code, async () =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                admin = await account.CreateAsync(body.Password);
                await clients.RecordAsync(AuditAction.Initialize, AuditEntry.Admin, AuditEntry.Succeeded);
                await transaction.CommitAsync();
            });
            await AdminSessionSetup.SignInAsync(context, admin);
        }
        catch (TodoException error)
        {
            await clients.RecordAsync(AuditAction.Initialize, AuditEntry.Admin, error.Code);
            throw;
        }
        return Results.NoContent();
    }

    // 修改密碼，與紀錄一起提交，無法記錄時密碼也不變。成功後撤銷包含目前在內的全部工作階段，須以新密碼重新登入。
    static async Task<IResult> ChangePasswordAsync(PasswordRequest body, HttpContext context, AdminAccount account, AdminSessions sessions,
        AdminAttempts attempts, ClientService clients, NextCueXDbContext db)
    {
        if (!attempts.TryAcquire(context, AuditAction.ChangePassword))
            return TooManyAttempts(context);
        try
        {
            var admin = await account.CheckAsync(body.CurrentPassword)
                ?? throw new TodoException(TodoErrorKind.Validation, "PASSWORD_MISMATCH", "目前密碼不正確。");
            await using var transaction = await db.Database.BeginTransactionAsync();
            await account.SetPasswordAsync(admin, body.NewPassword);
            await clients.RecordAsync(AuditAction.ChangePassword, AuditEntry.Admin, AuditEntry.Succeeded);
            await transaction.CommitAsync();
        }
        catch (TodoException error)
        {
            await clients.RecordAsync(AuditAction.ChangePassword, AuditEntry.Admin, error.Code);
            throw;
        }
        sessions.Clear();
        await context.SignOutAsync(AdminSessions.SchemeName);
        return Results.NoContent();
    }

    // 限制測試頻率，避免連續按下時觸發上游的登入失敗封鎖，或讓手機收到大量測試通知。
    static async Task<IResult> TestAsync(HttpContext context, AdminAttempts attempts, AuditAction action, Func<Task<NotificationTestResult>> run) =>
        attempts.TryAcquire(context, action) ? Results.Ok(await run()) : TooManyAttempts(context);

    // 超過嘗試次數。不寫入紀錄，避免大量嘗試塞滿資料庫。
    static IResult TooManyAttempts(HttpContext context)
    {
        context.Response.Headers.RetryAfter = "60";
        return Results.Json(new ErrorBody("RATE_LIMITED", "嘗試次數過多，請於一分鐘後再試。"), statusCode: StatusCodes.Status429TooManyRequests);
    }
}
