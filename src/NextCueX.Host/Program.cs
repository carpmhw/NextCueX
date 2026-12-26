using Microsoft.AspNetCore.Authentication;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NextCueX.Core;
using NextCueX.Host;
using NextCueX.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
if (AdminCommands.IsCommand(args))
    return AdminCommands.Run(args, ReadPaths(builder.Configuration), builder.Configuration, TimeProvider.System, Console.OpenStandardInput(), Console.Out);

var portal = AdminPortal.Read(builder.Configuration);
portal?.Listen(builder.WebHost, builder.Configuration);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(services => ReadPaths(services.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<BackupStore>();
builder.Services.AddHostedService<BackupSchedule>();
builder.Services.AddSingleton<CloudflareTeam>();
builder.Services.AddSingleton(services => new ClientOptions(services.GetRequiredService<CloudflareTeam>().Domain is not null));
builder.Services.AddScoped<IClientStore, SqliteClientStore>();
builder.Services.AddScoped<ClientRegistry>();
builder.Services.AddScoped<ClientService>();
AdminAccount.AddTo(builder.Services);
builder.Services.AddDbContext<NextCueXDbContext>((services, options) =>
{
    var path = services.GetRequiredService<StoragePaths>().Database;
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    options.UseSqlite(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
});
builder.Services.AddScoped<ITaskStore, SqliteTaskStore>();
builder.Services.AddScoped<TaskService>();
builder.Services.AddNotifications();
builder.Services.AddAuthentication(TokenAuthentication.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, TokenAuthentication>(TokenAuthentication.SchemeName, null)
    .AddCloudflareAccess();
if (portal is not null)
    builder.Services.AddAdminSession();
builder.Services.AddAuthorization();
builder.Services.AddRateLimits();
builder.Services.AddExceptionHandler<ErrorHandler>();
builder.Services.AddTaskMcp();
builder.Services.ConfigureHttpJsonOptions(options => TodoJson.Configure(options.SerializerOptions));
// 開發環境預設即會拋出，其他環境須明確開啟，才能由 ErrorHandler 統一回應格式。
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);

var app = builder.Build();
app.Services.GetRequiredService<NotificationOptions>();
var team = app.Services.GetRequiredService<CloudflareTeam>(); // 設定有誤時，在建立資料庫與開始監聽前就停止
var imported = LegacyClients.Import(app.Services.GetRequiredService<StoragePaths>(), app.Services.GetRequiredService<TimeProvider>(), app.Configuration);
if (imported is not null)
    app.Logger.LogInformation("已將 {Count} 個 Client 匯入資料庫，之後以資料庫為準，請從部署設定移除 NextCueX:Clients", imported);
else if (LegacyClients.IsConfigured(app.Configuration))
    app.Logger.LogWarning("部署設定仍有 NextCueX:Clients，但已不再使用，修改不會生效，請移除");
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<NextCueXDbContext>();
    Database.RejectNewer(db);
    db.Database.Migrate();
    // EF 只在建立資料庫時啟用 WAL，還原與清除後須重新設定，讀取才不會被寫入擋住。
    db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
    if (team.Domain is null && db.Clients.Any(c => c.Enabled && c.Auth == ClientAuth.Cloudflare))
        throw new InvalidOperationException("有啟用中的 Client 使用 Cloudflare 登入，但未設定 NextCueX:CloudflareTeam，拒絕啟動。");
    if (portal is not null && !db.AdminUsers.Any())
        app.Logger.LogWarning("後台已啟用，但尚未建立管理員，請在主機執行 admin-init");
    if (portal is null && !db.Clients.Any())
        app.Logger.LogWarning("沒有任何 Client，且未啟用後台，所有待辦存取都會被拒絕");
}

app.UseExceptionHandler(_ => { });
app.UseAdminPortal(portal); // 依連接埠分流，後台不經過以下的待辦流程
app.UseSourceCheck();
app.UseWebPage(); // 須在驗證與限流之前，載入頁面才不會占用匿名請求的額度
app.UseAuthentication();
app.UseRateLimiter(); // 須在驗證之後，才能依客戶端分別計算
app.UseAuthorization();
app.UseLastAccess(); // 須在授權之後，被拒絕的請求才不會更新時間
app.MapGet("/health", () => "OK").DisableRateLimiting();
app.MapTasks();
app.MapReminders();
app.MapGet("/api/status", async (BackupStore backups, NextCueXDbContext db, NotificationOptions notifications, CancellationToken ct) =>
{
    var (backup, copied) = backups.LastSuccess();
    var warnings = backups.Warnings();
    return new ServiceStatus(typeof(Program).Assembly.GetName().Version!.ToString(3), backup, copied,
        notifications.Enabled && await NotificationDispatcher.IsFailingAsync(db, ct) ? [.. warnings, "NOTIFICATION_FAILING"] : warnings);
}).RequireAuthorization();
app.MapMcp("/mcp").RequireAuthorization();
if (portal is not null)
    app.MapAdmin();
app.Run();
return 0;

// 讀取資料庫與備份的位置。備份預設放在資料庫旁，部署時另外指定到獨立的資料卷。
static StoragePaths ReadPaths(IConfiguration configuration)
{
    var database = Path.GetFullPath(configuration["NextCueX:DatabasePath"]
        ?? throw new InvalidOperationException("未設定 NextCueX:DatabasePath，拒絕啟動。"));
    return new(database, configuration["NextCueX:BackupPath"] is { Length: > 0 } backups
        ? Path.GetFullPath(backups) : Path.Combine(Path.GetDirectoryName(database)!, "backups"));
}

/// <summary>服務狀態。Warnings 為需要處理的代碼，不含待辦內容。</summary>
sealed record ServiceStatus(string Version, DateTime? LastBackupAtUtc, DateTime? LastCopiedAtUtc, IReadOnlyList<string> Warnings);
