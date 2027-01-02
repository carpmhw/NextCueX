using Microsoft.AspNetCore.Authentication;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NextCueX.Core;
using NextCueX.Host;
using NextCueX.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
if (AdminCommands.IsCommand(args))
    return AdminCommands.Run(args, ReadPaths(builder.Configuration), builder.Configuration, TimeProvider.System, Console.OpenStandardInput(), Console.Out);

var portal = AdminPortal.Read(builder.Configuration, ReadPaths(builder.Configuration).Keys, TimeProvider.System);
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
{
    builder.Services.AddAdminSession();
    builder.Services.AddSingleton(services => new AdminRuntime(LocalTime.Now(services.GetRequiredService<TimeProvider>()).Utc, portal.Certificate.NotAfter.ToUniversalTime()));
    builder.Services.AddScoped<AdminOverview>();
}
builder.Services.AddAuthorization();
builder.Services.AddRateLimits();
builder.Services.AddExceptionHandler<ErrorHandler>();
builder.Services.AddTaskMcp();
builder.Services.ConfigureHttpJsonOptions(options => TodoJson.Configure(options.SerializerOptions));
// 開發環境預設即會拋出，其他環境須明確開啟，才能由 ErrorHandler 統一回應格式。
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);

var app = builder.Build();
var (paths, clock) = (app.Services.GetRequiredService<StoragePaths>(), app.Services.GetRequiredService<TimeProvider>());
if (portal is not null)
{
    portal.LogCertificate(app.Logger);
    _ = app.Services.GetRequiredService<AdminRuntime>(); // 現在就建立，否則會記成第一次查看總覽的時間
}
var team = app.Services.GetRequiredService<CloudflareTeam>(); // 設定有誤時，在建立資料庫與開始監聽前就停止
var isolated = app.Services.GetRequiredService<NotificationOptions>().Isolated;
// 舊開關只在後台尚未儲存過摘要排程時使用，此時內容有誤也要在任何寫入之前就停止。
var summaries = app.Services.GetRequiredService<Lazy<SummaryDefaults>>();
var summariesSaved = SqliteSummaryStore.IsSaved(paths);
if (!summariesSaved)
    _ = summaries.Value;
var protector = app.Services.GetRequiredService<ICredentialProtector>();
// 隔離時不讀取通知設定、不解密，也不標記完成，日後解除時才會照常移轉。
var channel = isolated ? null : LegacyNotifications.Read(paths, app.Configuration, protector, summaries);
var imported = LegacyClients.Import(paths, clock, app.Configuration, allowEmpty: portal is not null);
if (imported > 0)
    app.Logger.LogInformation("已將 {Count} 個 Client 匯入資料庫，之後以資料庫為準，請從部署設定移除 NextCueX:Clients", imported);
else if (LegacyClients.IsConfigured(app.Configuration))
    app.Logger.LogWarning("部署設定仍有 NextCueX:Clients，但已不再使用，修改不會生效，請移除");
if (channel is not null)
    NotificationImport.Complete(paths, clock, channel);
if (isolated)
    app.Logger.LogWarning("通知隔離已開啟：不送出任何通知，也不可修改通知設定。確認後移除 NextCueX:NotificationIsolation 並重新啟動");
else if (channel?.Url is not null)
    app.Logger.LogInformation("已將通知設定移入資料庫，之後以資料庫為準，請從部署設定移除 NextCueX:Ntfy");
else if (LegacyNotifications.IsConfigured(app.Configuration))
    app.Logger.LogWarning("部署設定仍有 NextCueX:Ntfy，但已不再使用，修改不會生效，請移除");
if (summariesSaved && Notifications.HasSummarySwitches(app.Configuration))
    app.Logger.LogWarning("部署設定仍有 NextCueX:Summary，但摘要排程已改由後台管理，修改不會生效，請移除");
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<NextCueXDbContext>();
    scope.ServiceProvider.GetRequiredService<BackupStore>().Upgrade(db);
    // EF 只在建立資料庫時啟用 WAL，還原與清除後須重新設定，讀取才不會被寫入擋住。
    db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
    if (team.Domain is null && db.Clients.Any(c => c.Enabled && c.Auth == ClientAuth.Cloudflare))
        throw new InvalidOperationException("有啟用中的 Client 使用 Cloudflare 登入，但未設定 NextCueX:CloudflareTeam，拒絕啟動。");
    try
    {
        if (!isolated)
            db.NotificationSettings.AsNoTracking().Single().Open(protector); // 停用時也核對，否則要到重新啟用才會發現金鑰遺失
    }
    catch (TodoException error)
    {
        throw new InvalidOperationException($"{error.Message}請還原對應的金鑰目錄，或先以 NextCueX:NotificationIsolation 啟動核對資料，拒絕啟動。金鑰無法找回時，可在主機執行 reset-notifications 清除通知憑證，再到後台重填。");
    }
    if (portal is not null && !db.AdminUsers.Any())
        // 日誌不記錄憑證，設定碼是唯一的例外：只能用一次，建立管理員後就沒有用途。
        app.Logger.LogWarning("尚未建立管理員，請開啟後台並輸入設定碼 {Code}，重新啟動後會更換", app.Services.GetRequiredService<AdminSetup>().Begin());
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
app.UseMiddleware<LastAccess>(); // 須在授權之後，被拒絕的請求才不會更新時間
app.MapGet("/health", () => "OK").DisableRateLimiting();
app.MapTasks();
app.MapReminders();
app.MapGet("/api/status", async (BackupStore backups, NextCueXDbContext db, NotificationState notifications, TimeProvider clock, CancellationToken ct) =>
{
    var (backup, copied) = backups.LastSuccess();
    var warnings = backups.Warnings();
    if (isolated)
        warnings = [.. warnings, "NOTIFICATION_ISOLATED"];
    return new ServiceStatus(typeof(Program).Assembly.GetName().Version!.ToString(3), backup, copied,
        await notifications.IsEnabledAsync(ct) && (await DeliveryDiagnostics.ListFailingAsync(db, LocalTime.Now(clock).Utc, ct)).Count > 0 ? [.. warnings, "NOTIFICATION_FAILING"] : warnings);
}).RequireAuthorization();
app.MapMcp("/mcp").RequireAuthorization();
if (portal is not null)
    app.MapAdmin();
app.Run();
return 0;

// 讀取資料庫、備份與金鑰的位置。備份與金鑰預設放在資料庫旁，部署時另外指定到獨立的資料卷。
static StoragePaths ReadPaths(IConfiguration configuration)
{
    var database = Path.GetFullPath(configuration["NextCueX:DatabasePath"]
        ?? throw new InvalidOperationException("未設定 NextCueX:DatabasePath，拒絕啟動。"));
    return new(database, configuration["NextCueX:BackupPath"] is { Length: > 0 } backups
        ? Path.GetFullPath(backups) : Path.Combine(Path.GetDirectoryName(database)!, "backups"))
    {
        Keys = configuration["NextCueX:KeyPath"] is { Length: > 0 } keys ? Path.GetFullPath(keys) : Path.Combine(Path.GetDirectoryName(database)!, "keys"),
    };
}

/// <summary>服務狀態。Warnings 為需要處理的代碼，不含待辦內容。</summary>
sealed record ServiceStatus(string Version, DateTime? LastBackupAtUtc, DateTime? LastCopiedAtUtc, IReadOnlyList<string> Warnings);
