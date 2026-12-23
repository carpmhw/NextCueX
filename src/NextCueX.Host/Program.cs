using Microsoft.AspNetCore.Authentication;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NextCueX.Core;
using NextCueX.Host;
using NextCueX.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ClientRegistry>();
builder.Services.AddDbContext<NextCueXDbContext>((services, options) =>
{
    var path = Path.GetFullPath(services.GetRequiredService<IConfiguration>()["NextCueX:DatabasePath"]
        ?? throw new InvalidOperationException("未設定 NextCueX:DatabasePath，拒絕啟動。"));
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    options.UseSqlite(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
});
builder.Services.AddScoped<ITaskStore, SqliteTaskStore>();
builder.Services.AddScoped<TaskService>();
builder.Services.AddAuthentication(TokenAuthentication.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, TokenAuthentication>(TokenAuthentication.SchemeName, null);
builder.Services.AddAuthorization();
builder.Services.AddExceptionHandler<ErrorHandler>();
builder.Services.AddTaskMcp();
builder.Services.ConfigureHttpJsonOptions(options => TodoJson.Configure(options.SerializerOptions));
// 開發環境預設即會拋出，其他環境須明確開啟，才能由 ErrorHandler 統一回應格式。
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);

var app = builder.Build();
app.Services.GetRequiredService<ClientRegistry>(); // 設定有誤時，在建立資料庫與開始監聽前就停止
using (var scope = app.Services.CreateScope())
    scope.ServiceProvider.GetRequiredService<NextCueXDbContext>().Database.Migrate();

app.UseExceptionHandler(_ => { });
app.UseSourceCheck();
app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/health", () => "OK");
app.MapTasks();
app.MapMcp("/mcp").RequireAuthorization();
app.Run();
