#:sdk Microsoft.NET.Sdk.Web
#:package ModelContextProtocol.AspNetCore@2.5.0
#:property PublishAot=false

// P0 拋棄式測試伺服器：只有假資料，資料存在記憶體，停止即清空。不得沿用為正式服務。

using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

var token = Environment.GetEnvironmentVariable("TRIAL_TOKEN");
// 預設只限本機。通道程式在另一台機器時才設為 0.0.0.0，測完即關閉。
var host = Environment.GetEnvironmentVariable("TRIAL_HOST") ?? "127.0.0.1";
var builder = WebApplication.CreateBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
// 工具拒絕輸入屬預期結果，SDK 會連同堆疊印出，關閉以保持紀錄一行一筆。
builder.Logging.AddFilter("ModelContextProtocol", LogLevel.Critical);
builder.Services
    .AddMcpServer(options => options.ServerInstructions =
        "這是連線測試用的假資料伺服器。查詢用 list_trial_tasks，新增用 add_trial_task。只有工具回傳成功才可以說已記錄。")
    .WithHttpTransport()
    .WithTools<TrialTools>();
var app = builder.Build();

// 每個請求輸出一行 JSON，作為客戶端比較矩陣的證據。
// 只挑選列出的欄位：客戶端可能在 _meta 或標頭附帶帳號、位置與 token，這些都不得寫入紀錄。
app.Use(async (context, next) =>
{
    var request = context.Request;
    string? rpcMethod = null, tool = null, requestedVersion = null, client = null;
    if (HttpMethods.IsPost(request.Method))
    {
        request.EnableBuffering();
        try
        {
            using var body = await JsonDocument.ParseAsync(request.Body);
            if (body.RootElement.ValueKind == JsonValueKind.Object)
            {
                rpcMethod = body.RootElement.TryGetProperty("method", out var m) ? m.ToString() : null;
                if (body.RootElement.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object)
                {
                    tool = p.TryGetProperty("name", out var n) ? n.ToString() : null;
                    requestedVersion = p.TryGetProperty("protocolVersion", out var v) ? v.ToString() : null;
                    // 2026-07-28 起沒有 initialize，客戶端名稱改放在每個請求的 _meta。
                    client = p.TryGetProperty("clientInfo", out var c)
                        || (p.TryGetProperty("_meta", out var meta) && meta.TryGetProperty("io.modelcontextprotocol/clientInfo", out c))
                        ? c.ToString() : null;
                }
            }
        }
        catch (JsonException)
        {
            rpcMethod = "(非 JSON 內容)";
        }
        request.Body.Position = 0;
    }

    var authorization = request.Headers.Authorization.ToString();
    var expected = Encoding.UTF8.GetBytes($"Bearer {token}");
    if (token is null || CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(authorization), expected))
        await next();
    else
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;

    Console.WriteLine(JsonSerializer.Serialize(new
    {
        time = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz"),
        http = $"{request.Method} {request.Path}",
        status = context.Response.StatusCode,
        rpcMethod,
        tool,
        requestedVersion,
        versionHeader = request.Headers["MCP-Protocol-Version"].ToString(),
        client,
        userAgent = request.Headers.UserAgent.ToString(),
        // 沒有空白就分不出 scheme 與憑證，不記原文以免洩漏。
        authScheme = authorization.Contains(' ') ? authorization.Split(' ')[0] : authorization.Length > 0 ? "(無 scheme)" : "",
    }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
});

app.MapMcp("/mcp");
Console.WriteLine($"測試伺服器：http://{host}:18765/mcp（{(token is null ? "無驗證" : "需 Bearer token")}），Ctrl+C 停止");
app.Run($"http://{host}:18765");

record TrialTask(int Id, string Title, DateTimeOffset CreatedAt);

record TrialTaskList(DateTimeOffset ServerNow, IReadOnlyList<TrialTask> Tasks);

[McpServerToolType]
sealed class TrialTools
{
    static readonly Lock Gate = new();
    static readonly List<TrialTask> Tasks = [new(1, "假資料：更新 NAS 憑證", DateTimeOffset.Now)];

    // 唯讀標註必須如實填寫：ChatGPT 依此決定是否要求使用者確認。
    [McpServerTool(Name = "list_trial_tasks", ReadOnly = true, OpenWorld = false)]
    [Description("列出測試伺服器目前的所有假待辦。要確認先前新增的項目是否存在時使用。")]
    public static string List()
    {
        lock (Gate)
            return JsonSerializer.Serialize(new TrialTaskList(DateTimeOffset.Now, [.. Tasks]), JsonSerializerOptions.Web);
    }

    // 上限只為避免公開網址測試期間被塞爆記憶體，不代表正式規格。
    [McpServerTool(Name = "add_trial_task", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("在測試伺服器新增一筆假待辦，回傳編號。只可填入假資料。")]
    public static string Add([Description("待辦標題，去空白後 1 至 200 字")] string title)
    {
        title = title.Trim();
        if (title.Length is 0 or > 200)
            throw new McpException("標題去空白後須為 1 至 200 字，未寫入。");
        lock (Gate)
        {
            if (Tasks.Count >= 100)
                throw new McpException("測試資料已達 100 筆上限，請重新啟動伺服器，未寫入。");
            var task = new TrialTask(Tasks.Count + 1, title, DateTimeOffset.Now);
            Tasks.Add(task);
            return JsonSerializer.Serialize(task, JsonSerializerOptions.Web);
        }
    }
}
