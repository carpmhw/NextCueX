using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using NextCueX.Core;
using NextCueX.Host;
using NextCueX.Infrastructure;

namespace NextCueX.Tests;

/// <summary>可由測試推進的時鐘，起點為台北 2026-12-22（週二）09:00。</summary>
public sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-12-22T09:00:00+08:00");

    readonly System.Collections.Concurrent.ConcurrentDictionary<ManualTimer, byte> _timers = new();

    public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();

    /// <summary>計時器不會自行觸發，背景排程才不會與測試搶先執行。</summary>
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, () => callback(state)) { DueTime = dueTime };
        _timers.TryAdd(timer, 0);
        return timer;
    }

    /// <summary>觸發等待時間相符的計時器，回傳觸發的數量。</summary>
    public int Fire(TimeSpan dueTime)
    {
        var timers = _timers.Keys.Where(t => t.DueTime == dueTime).ToArray();
        foreach (var timer in timers)
            timer.Callback();
        return timers.Length;
    }

    sealed class ManualTimer(TestClock clock, Action callback) : ITimer
    {
        public TimeSpan DueTime { get; set; }
        public Action Callback => callback;
        public bool Change(TimeSpan dueTime, TimeSpan period) { DueTime = dueTime; return true; }
        public void Dispose() => clock._timers.TryRemove(this, out _);
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}

/// <summary>TokenFile 有值時改由檔案提供 token，Token 只供測試送出請求。Audience 有值時改以 Cloudflare 登入驗證。</summary>
public sealed record TestClient(string Name, string Token, string Access = "ReadWrite", string? TokenFile = null, string? Audience = null);

/// <summary>以實體 SQLite 檔案執行完整服務。每個測試各用一個暫存目錄，不共用資料。</summary>
public sealed class TestApp : IDisposable
{
    public static readonly TestClient ChatGpt = new("chatgpt", "token-chatgpt-0123456789abcdef0123456789");
    public static readonly TestClient Claude = new("claude", "token-claude-0123456789abcdef0123456789");
    public static readonly TestClient Phone = new("phone", "token-phone-0123456789abcdef0123456789");
    public static readonly TestClient Viewer = new("viewer", "token-viewer-0123456789abcdef0123456789", "ReadOnly");

    readonly string _directory = Directory.CreateTempSubdirectory("nextcuex-test-").FullName;
    readonly int? _port;
    readonly bool _quiet;
    WebApplicationFactory<Program>? _factory;

    public TestClock Clock { get; } = new();
    public LogSink Logs { get; } = new();
    public FakeCloudflare Cloudflare { get; } = new();
    public FakeNtfy Ntfy { get; } = new();
    public string DatabasePath => Path.Combine(_directory, "nextcuex.db");
    public HttpClient Http { get; private set; }

    /// <summary>未指定客戶端時，使用兩個可讀寫與一個唯讀的客戶端。</summary>
    public TestApp(params TestClient[] clients) => Http = Start(clients.Length > 0 ? clients : [ChatGpt, Claude, Viewer]);

    /// <summary>設定通知管道後啟動，可附加其他設定。</summary>
    public static TestApp WithReminders(params (string Key, string Value)[] settings) =>
        new([("NextCueX:Ntfy:Url", "http://ntfy"), ("NextCueX:Ntfy:Topic", "todo"), ("NextCueX:Ntfy:Token", FakeNtfy.Token), .. settings]);

    /// <summary>監聽實際的連接埠並開放手機頁，供瀏覽器連線。重新啟動時沿用同一個埠。</summary>
    public static TestApp ForBrowser() => new(FreePort());

    /// <summary>與手機頁相同，但不收集日誌。逐筆保存所有等級的日誌會拖慢服務並占用記憶體，使量測失真。</summary>
    public static TestApp ForBenchmark() => new(FreePort(), quiet: true);

    /// <summary>另外啟用後台的 HTTPS 入口並建立管理員。憑證由測試自行簽發，網域與手機頁相同。</summary>
    public static TestApp ForAdmin()
    {
        var app = new TestApp(FreePort());
        app.EnableAdmin(initialize: true);
        return app;
    }

    /// <summary>啟用後台但沒有管理員。fresh 為 true 時資料庫是全新的，也沒有設定客戶端。</summary>
    public static TestApp ForSetup(bool fresh = false)
    {
        var app = new TestApp(FreePort());
        app.EnableAdmin(initialize: false);
        if (fresh)
        {
            app.Release();
            foreach (var file in Directory.GetFiles(app._directory, "nextcuex.db*"))
                File.Delete(file);
            app.RestartWithoutClients();
        }
        return app;
    }

    /// <summary>最近一次啟動時，日誌列出的設定碼。沒有時為 null。</summary>
    public string? SetupCode => System.Text.RegularExpressions.Regex.Matches(Logs.Text, "設定碼 ([A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4})").LastOrDefault()?.Groups[1].Value;

    static int _lastPort = 20000 + Environment.ProcessId % 10000;

    /// <summary>找出目前沒有使用的連接埠。避開系統自動配發的範圍（Linux 由 32768 起），否則啟動前可能被其他測試的連線占用。</summary>
    static int FreePort()
    {
        while (true)
        {
            var port = Interlocked.Increment(ref _lastPort);
            using var probe = new System.Net.Sockets.TcpListener(IPAddress.Any, port);
            try
            {
                probe.Start();
                return port;
            }
            catch (System.Net.Sockets.SocketException)
            {
                // 已有其他程式使用，改試下一個
            }
        }
    }

    public const string AdminPassword = "測試密碼-correct-horse";

    int _adminPort;

    public string AdminUrl => $"https://{PageHost}:{_adminPort}";

    /// <summary>後台入口的完整設定，供個別案例改成錯誤的內容。</summary>
    public (string Key, string Value)[] AdminSettings { get; private set; } = [];

    /// <summary>簽發憑證並重新啟動，initialize 為 true 時先建立管理員。</summary>
    void EnableAdmin(bool initialize)
    {
        _adminPort = FreePort();
        AdminSettings = [("NextCueX:Admin:Host", PageHost), ("NextCueX:Admin:Port", $"{_adminPort}"), ("NextCueX:Admin:AllowedSources", "127.0.0.1;192.168.0.0/16"),
            ("NextCueX:Admin:CertificateFile", Path.Combine(_directory, "admin.crt")), ("NextCueX:Admin:KeyFile", Path.Combine(_directory, "admin.pem"))];
        Certify(Clock.Now.AddYears(1));
        Settings = [.. Settings, .. AdminSettings];
        Release();
        if (initialize)
        {
            var (code, output) = Admin(["admin-init", "-"], AdminPassword);
            Assert.True(code == 0, output);
        }
        Restart(ChatGpt, Claude, Viewer, Phone);
    }

    /// <summary>簽發在指定時刻到期的後台憑證，重新啟動後使用。到期日依測試時鐘決定，結果才不會隨執行日期改變。</summary>
    public void Certify(DateTimeOffset expires)
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest($"CN={PageHost}", rsa,
            System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var signed = request.CreateSelfSigned(Clock.Now.AddYears(-1), expires);
        File.WriteAllText(Path.Combine(_directory, "admin.crt"), signed.ExportCertificatePem());
        File.WriteAllText(Path.Combine(_directory, "admin.pem"), rsa.ExportPkcs8PrivateKeyPem());
    }

    /// <summary>以指定網域連到後台或公開的連接埠，保留 Cookie，並接受測試簽發的憑證。</summary>
    public HttpClient Browser(string? url = null)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectCallback = async (context, ct) =>
            {
                var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                await socket.ConnectAsync(IPAddress.Loopback, context.DnsEndPoint.Port, ct);
                return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            },
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        };
        return new(handler) { BaseAddress = new(url ?? AdminUrl) };
    }

    /// <summary>以指定的埠啟動，另加入手機專用的客戶端。</summary>
    TestApp(int port, bool quiet = false)
    {
        (_port, _quiet) = (port, quiet);
        // 不指定時會沿用 appsettings.json 的埠，與正在執行的服務相撞。
        Settings = [("Urls", $"http://localhost:{port}"), ("NextCueX:AllowedHosts", $"localhost;{PageHost}"), ("NextCueX:AllowedOrigins", PageUrl)];
        Http = Start([ChatGpt, Claude, Viewer, Phone]);
    }

    /// <summary>由測試瀏覽器對應到本機的網域。瀏覽器視 localhost 為安全環境，與手機以 http 連線的條件不同。</summary>
    public const string PageHost = "nas.test";

    public string PageUrl => $"http://{PageHost}:{_port}";

    /// <summary>以額外設定啟動，使用預設的三個客戶端。</summary>
    TestApp((string Key, string Value)[] settings)
    {
        Settings = settings;
        Http = Start([ChatGpt, Claude, Viewer]);
    }

    /// <summary>只建立暫存目錄，不啟動服務，供初始化與升級的案例使用。</summary>
    public static TestApp NotStarted() => new(started: false);

    TestApp(bool started) => Http = started ? Start([ChatGpt, Claude, Viewer]) : null!;

    /// <summary>客戶端以外的設定，重新啟動時生效。</summary>
    public (string Key, string Value)[] Settings { get; set; } = [];

    /// <summary>執行一輪通知排程，與背景服務呼叫相同的入口。</summary>
    public async Task Dispatch()
    {
        await using var scope = _factory!.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<NotificationDispatcher>().RunAsync(CancellationToken.None);
    }

    /// <summary>以同一個資料庫重新啟動服務。客戶端設定只在資料庫尚未初始化時有作用。</summary>
    public void Restart(params TestClient[] clients)
    {
        _factory?.Dispose();
        Http = Start(clients.Length > 0 ? clients : [ChatGpt, Claude, Viewer]);
    }

    /// <summary>移除部署設定中的客戶端後重新啟動。</summary>
    public void RestartWithoutClients()
    {
        _factory?.Dispose();
        Http = Start([]);
    }

    /// <summary>以管理服務執行一次異動，與後台呼叫相同的入口。</summary>
    public async Task<T> Manage<T>(Func<ClientService, Task<T>> action)
    {
        await using var scope = _factory!.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<ClientService>());
    }

    /// <summary>以管理服務修改或測試通知設定，與後台呼叫相同的入口。</summary>
    public async Task<T> Notify<T>(Func<NotificationService, Task<T>> action)
    {
        await using var scope = _factory!.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<NotificationService>());
    }

    /// <summary>修改通知設定，自動附上目前的版本。</summary>
    public Task<NotificationView> Configure(bool? enabled = null, string? url = null, string? topic = null, string? token = null,
        bool? access = null, string? id = null, string? secret = null) => Notify(async service =>
        await service.UpdateAsync(new(NewId(), (await service.GetAsync(default)).Version, enabled, url, topic, token, access, id, secret), default));

    /// <summary>儲存摘要排程，自動附上目前的版本，未提供的報別維持原值。</summary>
    public Task<SummarySettingsView> Schedule(SummaryPlan? daily = null, SummaryPlan? weekly = null, SummaryPlan? evening = null) => Notify(async service =>
        await service.UpdateSummariesAsync(new(NewId(), (await service.GetSummariesAsync(default)).Version, daily, weekly, evening), default));

    /// <summary>以目前時刻查詢各摘要的下一個時段，與後台呼叫相同的入口。</summary>
    public async Task<NextSummaries> NextSummaries()
    {
        await using var scope = _factory!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SummarySchedule>().GetNextSummariesAsync(LocalTime.Now(Clock).Utc, default);
    }

    /// <summary>移除部署設定中的 Client 與通知後重新啟動，代表移轉完成後的正式環境。</summary>
    public void RestartMigrated()
    {
        Settings = [.. Settings.Where(s => !s.Key.StartsWith("NextCueX:Ntfy"))];
        RestartWithoutClients();
    }

    /// <summary>通知憑證的金鑰目錄。</summary>
    public string KeyPath => Paths.Keys;

    /// <summary>依名稱取得目前的 Client 設定。</summary>
    public async Task<ClientDetail> Client(string name) => (await Manage(clients => clients.ListAsync(default))).Items.Single(c => c.Name == name);

    /// <summary>刪除指定的 Client。</summary>
    public async Task Remove(string name)
    {
        var client = await Client(name);
        await Manage(clients => clients.DeleteAsync(client.Id, new(NewId(), client.Version), default));
    }

    /// <summary>部署設定中的客戶端，與正式環境的寫法相同。</summary>
    public static IEnumerable<KeyValuePair<string, string>> ClientSettings(params TestClient[] clients)
    {
        var settings = clients.SelectMany((c, i) => new[]
        {
            KeyValuePair.Create($"NextCueX:Clients:{i}:Name", c.Name),
            c.Audience is not null ? KeyValuePair.Create($"NextCueX:Clients:{i}:CloudflareAudience", c.Audience)
                : c.TokenFile is null
                ? KeyValuePair.Create($"NextCueX:Clients:{i}:Token", c.Token)
                : KeyValuePair.Create($"NextCueX:Clients:{i}:TokenFile", c.TokenFile),
            KeyValuePair.Create($"NextCueX:Clients:{i}:CloudflareEmail", c.Audience is null ? "" : FakeCloudflare.Email),
            KeyValuePair.Create($"NextCueX:Clients:{i}:Access", c.Access),
        });
        return clients.Any(c => c.Audience is not null)
            ? settings.Append(KeyValuePair.Create("NextCueX:CloudflareTeam", FakeCloudflare.Team)) : settings;
    }

    /// <summary>以客戶端清單啟動，預設以 ChatGPT 的身分送出請求。</summary>
    HttpClient Start(TestClient[] clients)
    {
        _factory = CreateFactory(ClientSettings(clients).Concat(Settings.Select(s => KeyValuePair.Create(s.Key, s.Value))));
        if (_port is not null)
            _factory.UseKestrel();
        return As(ChatGpt);
    }

    /// <summary>固定使用 Production 環境，避免開發環境的寬鬆行為掩蓋問題。</summary>
    WebApplicationFactory<Program> CreateFactory(IEnumerable<KeyValuePair<string, string>> settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Production");
            host.UseSetting("NextCueX:DatabasePath", DatabasePath);
            foreach (var (key, value) in settings)
                host.UseSetting(key, value);
            host.ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                if (!_quiet)
                    logging.AddProvider(Logs).SetMinimumLevel(LogLevel.Trace).AddFilter<LogSink>(null, LogLevel.Trace);
            });
            host.ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock))
                .Configure<JwtBearerOptions>(TokenAuthentication.CloudflareScheme, options => options.BackchannelHttpHandler = Cloudflare)
                .AddHttpClient(Notifications.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Ntfy));
        });

    /// <summary>以指定設定在新的資料庫啟動，回傳拒絕啟動的例外；啟動成功則測試失敗。</summary>
    public static Exception StartupFailure(params (string Key, string Value)[] settings)
    {
        using var app = NotStarted();
        using var factory = app.CreateFactory(settings.Select(s => KeyValuePair.Create(s.Key, s.Value)));
        return Assert.ThrowsAny<InvalidOperationException>(() => factory.CreateClient());
    }

    /// <summary>以指定客戶端的身分建立連線。</summary>
    public HttpClient As(TestClient client) => WithToken(client.Token);

    /// <summary>以任意 token 建立連線，null 代表不附驗證標頭。</summary>
    public HttpClient WithToken(string? token)
    {
        var http = _factory!.CreateClient();
        if (_port is not null)
            http.BaseAddress = new($"http://localhost:{_port}"); // 啟用後台時有兩個位址，預設會選到後台
        if (token is not null)
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    /// <summary>模擬經 Cloudflare 轉送的請求。原本的 Authorization 可能一併送達，因此預設附上無法辨識的內容。</summary>
    public HttpClient ViaCloudflare(string assertion, string? token = "oauth:opaque")
    {
        var http = WithToken(token);
        http.DefaultRequestHeaders.Add("Cf-Access-Jwt-Assertion", assertion);
        return http;
    }

    /// <summary>以官方客戶端函式庫建立一條新的 MCP 連線。</summary>
    public Task<McpClient> Mcp(TestClient? client = null) => Mcp(As(client ?? ChatGpt));

    /// <summary>以已附上身分的 HTTP 連線建立 MCP 連線。</summary>
    public static Task<McpClient> Mcp(HttpClient http)
    {
        var options = new HttpClientTransportOptions { Endpoint = new(http.BaseAddress!, "/mcp"), TransportMode = HttpTransportMode.StreamableHttp };
        return McpClient.CreateAsync(new HttpClientTransport(options, http));
    }

    /// <summary>送出請求並核對狀態碼，回傳 JSON 內容。</summary>
    public async Task<JsonNode> Send(HttpMethod method, string url, object? body = null,
        HttpStatusCode expect = HttpStatusCode.OK, HttpClient? http = null)
    {
        using var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await (http ?? Http).SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(expect == response.StatusCode, $"{method} {url} 預期 {(int)expect}，實際 {(int)response.StatusCode}：{text}");
        return JsonNode.Parse(text)!;
    }

    /// <summary>讀取並核對狀態碼。</summary>
    public Task<JsonNode> Get(string url, HttpStatusCode expect = HttpStatusCode.OK) => Send(HttpMethod.Get, url, null, expect);

    /// <summary>新增待辦並回傳完整結果。未指定 requestId 時自動產生。</summary>
    public Task<JsonNode> Create(string title, object? fields = null, HttpStatusCode expect = HttpStatusCode.Created,
        string? requestId = null, HttpClient? http = null)
    {
        var body = (JsonObject)(fields is null ? new JsonObject() : System.Text.Json.JsonSerializer.SerializeToNode(fields)!);
        body["title"] = title;
        body["requestId"] = requestId ?? NewId();
        return Send(HttpMethod.Post, "/api/tasks", body, expect, http);
    }

    /// <summary>新增待辦並回傳編號。</summary>
    public async Task<int> Add(string title, object? fields = null) => (await Create(title, fields))["task"]!["id"]!.GetValue<int>();

    /// <summary>局部修改，patch 與 clear 原樣送出以便測試不合法的組合。</summary>
    public Task<JsonNode> Patch(int id, int version, object? patch, string[]? clear = null,
        HttpStatusCode expect = HttpStatusCode.OK, string? requestId = null, HttpClient? http = null) =>
        Send(HttpMethod.Patch, $"/api/tasks/{id}",
            new { requestId = requestId ?? NewId(), expectedVersion = version, patch, clearFields = clear }, expect, http);

    /// <summary>透過專用路徑變更狀態。</summary>
    public Task<JsonNode> SetStatus(int id, int version, string status, HttpStatusCode expect = HttpStatusCode.OK,
        HttpClient? http = null) =>
        Send(HttpMethod.Post, $"/api/tasks/{id}/status",
            new { requestId = NewId(), expectedVersion = version, status }, expect, http);

    /// <summary>重新讀取單筆，用來確認實際儲存的內容。</summary>
    public async Task<JsonNode> Task(int id) => (await Get($"/api/tasks/{id}"))["task"]!;

    /// <summary>讀取單筆的歷程。</summary>
    public async Task<JsonArray> Events(int id) => (await Get($"/api/tasks/{id}/events"))["events"]!.AsArray();

    /// <summary>回傳摘要中各組的編號，略過空組，格式為「組別:編號,編號」。</summary>
    public async Task<string[]> Summary(string query = "")
    {
        var summary = await Get("/api/summary" + query);
        return [.. summary["groups"]!.AsArray()
            .Where(g => g!["count"]!.GetValue<int>() > 0)
            .Select(g => $"{g!["group"]}:{string.Join(',', g["items"]!.AsArray().Select(i => i!["id"]))}")];
    }

    /// <summary>備份、匯入等主機工具使用的路徑，與服務相同。</summary>
    public StoragePaths Paths => new(DatabasePath, Path.Combine(_directory, "backups"));

    /// <summary>等候啟動後的每日備份完成，之後的備份狀態才是固定的。</summary>
    public async Task<BackupStore> BackedUp()
    {
        var store = new BackupStore(Paths, Clock);
        for (var i = 0; i < 200 && store.List().Count == 0; i++)
            await System.Threading.Tasks.Task.Delay(50);
        Assert.NotEmpty(store.List());
        return store;
    }

    /// <summary>持有一條連線，代表服務正在使用資料庫。平行測試會清空共用的連線池，因此不能依賴服務本身的連線。</summary>
    public SqliteConnection Hold()
    {
        var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Tasks";
        command.ExecuteScalar();
        return connection;
    }

    /// <summary>停止服務，模擬維護時段。</summary>
    public void Stop() => _factory!.Dispose();

    /// <summary>停止服務並釋放資料庫，供須獨占檔案的主機命令使用。</summary>
    public void Release()
    {
        Stop();
        SqliteConnection.ClearAllPools();
    }

    /// <summary>執行主機管理命令，回傳結束碼與畫面輸出。</summary>
    public (int Code, string Output) Admin(string[] args, string input = "", StoragePaths? paths = null,
        IEnumerable<KeyValuePair<string, string>>? settings = null)
    {
        using var stdin = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(input));
        var output = new StringWriter();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection((settings ?? []).Select(s => KeyValuePair.Create(s.Key, (string?)s.Value))).Build();
        return (AdminCommands.Run(args, paths ?? Paths, configuration, Clock, stdin, output), output.ToString());
    }

    /// <summary>直接查詢資料庫檔案，用來核對服務沒有回報的儲存內容。</summary>
    public T Sql<T>(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (T)Convert.ChangeType(command.ExecuteScalar() ?? "", typeof(T));
    }

    /// <summary>以獨立連線執行 SQL，模擬服務以外的資料庫狀態。</summary>
    public void Execute(string sql) => Sql<string>(sql);

    /// <summary>產生不重複的請求識別碼。</summary>
    public static string NewId() => Guid.NewGuid().ToString();

    /// <summary>先釋放連線池再刪除檔案，否則資料庫檔仍被占用。</summary>
    public void Dispose()
    {
        _factory?.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
    }
}

/// <summary>收集所有等級的日誌，用來確認沒有洩漏。</summary>
public sealed class LogSink : ILoggerProvider, ILogger
{
    readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();

    public IEnumerable<string> Lines => _lines;
    public string Text => string.Join('\n', _lines);

    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull { _lines.Enqueue($"{state}"); return null; }
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format) =>
        _lines.Enqueue($"{level} {format(state, error)} {error}");
    public void Dispose() { }
}
