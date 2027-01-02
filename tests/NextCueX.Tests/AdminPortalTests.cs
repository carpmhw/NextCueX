using System.Net;

namespace NextCueX.Tests;

/// <summary>後台入口的網路邊界：只在啟用的 HTTPS 埠，且網域與來源都符合時提供。</summary>
public class AdminPortalTests
{
    static readonly string[] Paths = ["/admin", "/admin/", "/ADMIN/index.html", "/admin/app.js", "/admin/api/session", "/admin/api/clients", "/admin/api/overview"];

    [Fact]
    public async Task 預設關閉_即使開放手機頁也沒有後台()
    {
        using var app = new TestApp { Settings = [("NextCueX:AllowedOrigins", "http://localhost")] };
        app.Restart();
        foreach (var path in Paths)
            Assert.Equal(HttpStatusCode.NotFound, (await app.Http.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Http.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task 只在_HTTPS_入口提供後台_不提供待辦與手機頁()
    {
        using var app = TestApp.ForAdmin();
        var admin = app.Browser();
        var page = await admin.GetAsync("/admin/");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.StartsWith("default-src 'none'", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", page.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("/admin/", new Uri(new Uri(app.AdminUrl), (await admin.GetAsync("/admin")).Headers.Location!).AbsolutePath);
        admin.DefaultRequestHeaders.Authorization = new("Bearer", TestApp.ChatGpt.Token);
        foreach (var path in new[] { "/", "/index.html", "/app.js", "/api/tasks", "/mcp", "/health", "/administrator" })
            Assert.True(HttpStatusCode.NotFound == (await admin.GetAsync(path)).StatusCode, path);
    }

    [Fact]
    public async Task 公開入口即使附上管理_Cookie_或轉送標頭也沒有後台()
    {
        using var app = TestApp.ForAdmin();
        var session = await AdminSession.SignedIn(app);
        await session.Get("/clients");
        var open = app.Browser(app.PageUrl);
        open.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        open.DefaultRequestHeaders.Add("X-Forwarded-Host", new Uri(app.AdminUrl).Authority);
        open.DefaultRequestHeaders.Add("X-Forwarded-For", "127.0.0.1");
        open.DefaultRequestHeaders.Add("Cookie", await Cookie(app));
        foreach (var path in Paths.Append("//admin/api/clients").Append("/%61dmin/api/clients"))
            Assert.True(HttpStatusCode.NotFound == (await open.GetAsync(new Uri(app.PageUrl + path))).StatusCode, path);
        Assert.Equal(HttpStatusCode.Unauthorized, (await open.GetAsync("/api/tasks")).StatusCode);

        var plain = app.Browser(app.AdminUrl.Replace("https", "http"));
        await Assert.ThrowsAsync<HttpRequestException>(() => plain.GetAsync("/admin/"));
    }

    [Fact]
    public async Task 系統總覽只供管理員讀取_匿名健康檢查與狀態端點維持原樣()
    {
        using var app = TestApp.ForAdmin();
        await app.BackedUp();
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Browser().GetAsync("/admin/api/overview")).StatusCode);
        var client = app.Browser();
        client.DefaultRequestHeaders.Authorization = new("Bearer", TestApp.ChatGpt.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/admin/api/overview")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Http.GetAsync("/admin/api/overview")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Http.GetAsync("/api/overview")).StatusCode);

        var session = await AdminSession.SignedIn(app);
        var overview = await session.Get("/overview");
        await session.Send(HttpMethod.Post, "/overview", new { }, HttpStatusCode.MethodNotAllowed); // 只有讀取
        Assert.Equal("OK", await app.WithToken(null).GetStringAsync("/health"));
        var status = (await app.Get("/api/status")).AsObject();
        Assert.Equal(["version", "lastBackupAtUtc", "warnings"], status.Select(field => field.Key));
        Assert.Equal((string?)status["version"], (string?)overview["version"]);
    }

    /// <summary>登入並取出 Cookie，供刻意送往其他入口。</summary>
    static async Task<string> Cookie(TestApp app)
    {
        var http = app.Browser();
        var start = await http.GetAsync("/admin/api/session");
        var csrf = System.Text.Json.Nodes.JsonNode.Parse(await start.Content.ReadAsStringAsync())!["csrfToken"]!;
        using var login = new HttpRequestMessage(HttpMethod.Post, "/admin/api/login") { Content = System.Net.Http.Json.JsonContent.Create(new { password = TestApp.AdminPassword }) };
        login.Headers.Add("Origin", app.AdminUrl);
        login.Headers.Add("X-CSRF-Token", (string?)csrf);
        var cookie = (await http.SendAsync(login)).Headers.GetValues("Set-Cookie").Single(c => c.Contains("nextcuex-admin"));
        foreach (var attribute in new[] { "path=/admin", "secure", "httponly", "samesite=strict" })
            Assert.Contains(attribute, cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);
        return cookie.Split(';')[0];
    }

    [Fact]
    public async Task 其他網域_未允許的來源與經轉送的請求一律拒絕()
    {
        using var app = TestApp.ForAdmin();
        using (var other = new HttpRequestMessage(HttpMethod.Get, "/admin/") { Headers = { Host = "evil.example" } })
            Assert.Equal(HttpStatusCode.Forbidden, (await app.Browser().SendAsync(other)).StatusCode);
        // 後台不應放在代理或 Tunnel 之後，出現轉送標頭代表入口設定錯誤
        foreach (var header in new[] { "Forwarded", "X-Forwarded-For", "X-Forwarded-Proto", "CF-Connecting-IP", "CF-Ray" })
        {
            using var forwarded = new HttpRequestMessage(HttpMethod.Get, "/admin/");
            forwarded.Headers.TryAddWithoutValidation(header, "127.0.0.1");
            Assert.True(HttpStatusCode.Forbidden == (await app.Browser().SendAsync(forwarded)).StatusCode, header);
        }

        app.Settings = [.. app.Settings, ("NextCueX:Admin:AllowedSources", "192.168.0.0/16;10.0.0.5")];
        app.Restart();
        var http = app.Browser();
        foreach (var path in Paths)
            Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(path)).StatusCode);
        Assert.Contains("拒絕後台連線，來源 127.0.0.1", app.Logs.Text);
        Assert.Equal(HttpStatusCode.OK, (await app.Http.GetAsync("/api/tasks")).StatusCode);
    }

    [Theory]
    [InlineData("Host", "")]
    [InlineData("Host", "https://nas.test")]
    [InlineData("Host", "*")]
    [InlineData("Host", "nas.test:5182")]
    [InlineData("Port", "0")]
    [InlineData("Port", "abc")]
    [InlineData("AllowedSources", "")]
    [InlineData("AllowedSources", "*")]
    [InlineData("AllowedSources", "0.0.0.0/0")]
    [InlineData("AllowedSources", "::/0")]
    [InlineData("AllowedSources", "192.168.1.0/24;8.8.8.0/24")]
    [InlineData("AllowedSources", "192.0.0.0/8")]
    [InlineData("CertificateFile", "")]
    [InlineData("CertificateFile", "/不存在.crt")]
    [InlineData("KeyFile", "")]
    [InlineData("KeyFile", "/不存在.pem")]
    public void 設定不完整或過寬時拒絕啟動(string key, string value)
    {
        using var app = TestApp.ForAdmin();
        app.Settings = [.. app.Settings, ($"NextCueX:Admin:{key}", value)];
        Assert.Contains($"NextCueX:Admin:{key}", Assert.ThrowsAny<InvalidOperationException>(() => app.Restart()).Message);
        Assert.False(File.Exists(Path.Combine(app.KeyPath, "admin.pem"))); // 自備憑證有誤時不可默默改用自簽
    }

    [Fact]
    public void 啟用框架的轉送標頭時拒絕啟動()
    {
        using var app = TestApp.ForAdmin();
        app.Settings = [.. app.Settings, ("ForwardedHeaders_Enabled", "true")];
        Assert.Contains("ForwardedHeaders", Assert.ThrowsAny<InvalidOperationException>(() => app.Restart()).Message);
    }
}
