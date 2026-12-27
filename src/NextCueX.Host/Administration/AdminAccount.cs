using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using NextCueX.Core;
using NextCueX.Infrastructure;

namespace NextCueX.Host;

/// <summary>唯一的管理員帳號。由主機命令或首次設定建立，忘記密碼只能在主機復原。</summary>
public sealed class AdminAccount(UserManager<IdentityUser> users)
{
    public const int MinimumLength = 8;

    // 註冊帳號管理。只採長度規則，不強制字元組合。
    public static void AddTo(IServiceCollection services)
    {
        services.AddIdentityCore<IdentityUser>(options =>
        {
            options.Password.RequiredLength = MinimumLength;
            options.Password.RequireDigit = options.Password.RequireLowercase = false;
            options.Password.RequireUppercase = options.Password.RequireNonAlphanumeric = false;
        }).AddEntityFrameworkStores<NextCueXDbContext>();
        services.AddScoped<AdminAccount>();
    }

    // 取得管理員，尚未初始化時回傳 null。
    public Task<IdentityUser?> FindAsync() => users.FindByNameAsync(AuditEntry.Admin);

    // 核對密碼，不符或尚未初始化時回傳 null。後續須使用回傳的帳號，重新查詢可能已是改密後的狀態。
    public async Task<IdentityUser?> CheckAsync(string? password) =>
        await FindAsync() is { } user && !string.IsNullOrEmpty(password) && await users.CheckPasswordAsync(user, password) ? user : null;

    // 建立管理員並回傳帳號。
    public async Task<IdentityUser> CreateAsync(string? password)
    {
        CheckLength(password);
        var user = new IdentityUser(AuditEntry.Admin);
        Check(await users.CreateAsync(user, password!));
        return user;
    }

    // 換上新密碼並更新安全戳，既有工作階段隨之失效。
    public async Task SetPasswordAsync(IdentityUser user, string? password)
    {
        CheckLength(password);
        user.PasswordHash = users.PasswordHasher.HashPassword(user, password!);
        Check(await users.UpdateSecurityStampAsync(user));
    }

    // 事先檢查長度，讓主機命令在建立資料庫之前就能拒絕。
    public static void CheckLength(string? password)
    {
        if (password is not { Length: >= MinimumLength and <= 200 })
            throw new TodoException(TodoErrorKind.Validation, "PASSWORD_INVALID", $"密碼須為 {MinimumLength} 至 200 字元。");
    }

    // 輸入都已先驗證，仍失敗代表資料狀態異常。
    static void Check(IdentityResult result)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException($"無法更新管理員帳號：{string.Join('、', result.Errors.Select(e => e.Code))}");
    }

    // 供主機命令在服務停止時操作帳號，並留下紀錄。
    public static void RunOffline(StoragePaths paths, TimeProvider clock, AuditAction action, Func<AdminAccount, Task> change)
    {
        var services = new ServiceCollection().AddLogging().AddDbContext<NextCueXDbContext>(options =>
            options.UseSqlite(new SqliteConnectionStringBuilder { DataSource = paths.Database, Pooling = false }.ToString()));
        AddTo(services);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<NextCueXDbContext>();
        new BackupStore(paths, clock).Upgrade(db);
        using var transaction = db.Database.BeginTransaction();
        change(scope.ServiceProvider.GetRequiredService<AdminAccount>()).GetAwaiter().GetResult();
        db.AuditEntries.Add(new() { OccurredAtUtc = LocalTime.Now(clock).Utc, Action = action, Target = AuditEntry.Admin });
        db.SaveChanges();
        transaction.Commit();
    }
}
