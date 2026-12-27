using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using NextCueX.Core;

namespace NextCueX.Host;

/// <summary>後台的工作階段。只存在記憶體，Cookie 內只有識別碼，因此可立即撤銷，重新啟動後全部失效。</summary>
public sealed class AdminSessions(TimeProvider clock) : ITicketStore
{
    public const string SchemeName = "Admin";

    /// <summary>登入當時的安全戳。改密或離線復原後不再相符，即使工作階段仍在也視為失效。</summary>
    public const string StampClaim = "stamp";

    readonly ConcurrentDictionary<string, AuthenticationTicket> _tickets = new();

    // 建立工作階段，順便清掉已過期的，避免長期累積。
    public Task<string> StoreAsync(AuthenticationTicket ticket)
    {
        foreach (var (old, expired) in _tickets)
        {
            if (expired.Properties.ExpiresUtc < clock.GetUtcNow())
                _tickets.TryRemove(old, out _);
        }
        var key = RandomNumberGenerator.GetHexString(64);
        _tickets[key] = ticket;
        return Task.FromResult(key);
    }

    // 延長期限。只更新仍存在的，否則處理中的請求會把剛撤銷的工作階段加回來。
    public Task RenewAsync(string key, AuthenticationTicket ticket)
    {
        if (_tickets.TryGetValue(key, out var current))
            _tickets.TryUpdate(key, ticket, current);
        return Task.CompletedTask;
    }

    // 取得工作階段，已撤銷時回傳 null。
    public Task<AuthenticationTicket?> RetrieveAsync(string key) => Task.FromResult(_tickets.GetValueOrDefault(key));

    // 撤銷單一工作階段，用於登出。
    public Task RemoveAsync(string key)
    {
        _tickets.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    // 撤銷全部，用於修改密碼。
    public void Clear() => _tickets.Clear();
}

/// <summary>每個來源對同一種操作每分鐘 5 次，用於密碼嘗試與通知測試。各種操作分開計算，忘記目前密碼時仍可重新登入。</summary>
public sealed class AdminAttempts : IDisposable
{
    readonly PartitionedRateLimiter<(IPAddress Source, AuditAction Action)> _limiter =
        PartitionedRateLimiter.Create<(IPAddress Source, AuditAction Action), (IPAddress, AuditAction)>(key =>
            RateLimitPartition.GetFixedWindowLimiter(key, _ => new() { PermitLimit = 5, Window = TimeSpan.FromMinutes(1) }));

    // 計入一次嘗試，超過上限時回傳 false。
    public bool TryAcquire(HttpContext context, AuditAction action)
    {
        using var lease = _limiter.AttemptAcquire((context.Connection.RemoteIpAddress!.MapToIPv6(), action));
        return lease.IsAcquired;
    }

    public void Dispose() => _limiter.Dispose();
}

public static class AdminSessionSetup
{
    // 註冊 Cookie 登入與防偽。與待辦的驗證方式完全分開，兩邊的身分不可互用。
    public static void AddAdminSession(this IServiceCollection services)
    {
        services.AddSingleton<AdminSessions>();
        services.AddSingleton<AdminAttempts>();
        services.AddSingleton<AdminSetup>();
        // 工作階段本來就不跨重新啟動，金鑰也不寫入磁碟。
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddAntiforgery(options =>
        {
            options.HeaderName = "X-CSRF-Token";
            options.Cookie.Name = "__Secure-nextcuex-csrf";
            options.Cookie.Path = AdminPortal.Path;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Strict;
        });
        services.AddAuthentication().AddCookie(AdminSessions.SchemeName);
        services.AddOptions<CookieAuthenticationOptions>(AdminSessions.SchemeName).Configure<AdminSessions>((options, sessions) =>
        {
            options.SessionStore = sessions;
            options.Cookie.Name = "__Secure-nextcuex-admin";
            options.Cookie.Path = AdminPortal.Path;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.HttpOnly = true;
            options.ExpireTimeSpan = TimeSpan.FromMinutes(30);
            options.Events = new()
            {
                // 內建只在過半時才延長，會使實際閒置時間短於 30 分鐘。
                OnCheckSlidingExpiration = context =>
                {
                    context.ShouldRenew = true;
                    return Task.CompletedTask;
                },
                OnValidatePrincipal = async context =>
                {
                    var admin = await context.HttpContext.RequestServices.GetRequiredService<AdminAccount>().FindAsync();
                    if (admin is null || context.Principal!.FindFirstValue(AdminSessions.StampClaim) != admin.SecurityStamp)
                        context.RejectPrincipal();
                },
                OnRedirectToLogin = context => WriteUnauthorized(context.Response),
                OnRedirectToAccessDenied = context => WriteUnauthorized(context.Response),
            };
        });
    }

    // API 回 401 而不轉址，由畫面切換到登入。
    static Task WriteUnauthorized(HttpResponse response)
    {
        response.StatusCode = StatusCodes.Status401Unauthorized;
        return response.WriteAsJsonAsync(new ErrorBody("UNAUTHORIZED", "尚未登入，或登入已失效。"));
    }

    // 辨識登入身分，並檢查所有異動的來源與防偽權杖，包含登入與登出。
    public static void UseAdminSession(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        if (await context.AuthenticateAsync(AdminSessions.SchemeName) is { Principal: { } user })
            context.User = user;
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            if (context.Request.Headers.Origin != $"https://{context.Request.Host}")
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new ErrorBody("SOURCE_NOT_ALLOWED", "只接受由後台頁面送出的操作。"));
                return;
            }
            if (!await context.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(context))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(new ErrorBody("CSRF_INVALID", "頁面已過期，請重新整理後再試。"));
                return;
            }
        }
        await next();
    });

    // 建立工作階段並送出 Cookie。
    public static Task SignInAsync(HttpContext context, IdentityUser admin) =>
        context.SignInAsync(AdminSessions.SchemeName, new(new ClaimsIdentity(
            [new(ClaimTypes.NameIdentifier, admin.Id), new(ClaimTypes.Name, admin.UserName!), new(AdminSessions.StampClaim, admin.SecurityStamp!)],
            AdminSessions.SchemeName)));
}
