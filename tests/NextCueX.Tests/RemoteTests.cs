using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;

namespace NextCueX.Tests;

public class RemoteTests
{
    static readonly TestClient Remote = new("chatgpt-remote", "", Audience: FakeCloudflare.Audience);
    static readonly TestClient RemoteViewer = new("viewer-remote", "", "ReadOnly", Audience: "aud-viewer");

    [Fact]
    public async Task 登入與_token_客戶端可修改同一筆且歷程各自記名()
    {
        using var app = new TestApp(Remote, TestApp.Claude);
        var remote = app.ViaCloudflare(app.Cloudflare.Sign());
        await using (var mcp = await TestApp.Mcp(remote))
        {
            var created = await mcp.CallToolAsync("create_task", new Dictionary<string, object?> { ["title"] = "繳費", ["requestId"] = "r1" });
            Assert.NotEqual(true, created.IsError);
        }
        await app.Patch(1, 1, new { notes = "x" }, http: app.As(TestApp.Claude));
        await app.Patch(1, 2, new { notes = "y" }, http: remote);

        var events = await app.Send(HttpMethod.Get, "/api/tasks/1/events", http: remote);
        Assert.Equal(["chatgpt-remote", "claude", "chatgpt-remote"], events["events"]!.AsArray().Select(e => (string?)e!["client"]));
    }

    /// <summary>改成兩分鐘前到期。起始時間須一併提前，否則會因起訖顛倒被拒，測不到過期。</summary>
    static void Expire(JsonObject payload)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        (payload["iat"], payload["nbf"], payload["exp"]) = (now - 1020, now - 1020, now - 120);
    }

    [Fact]
    public async Task 無效的登入憑證不可讀寫()
    {
        using var app = new TestApp(Remote, TestApp.Claude);
        var future = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();
        using var otherKey = RSA.Create(2048);
        var assertions = new Dictionary<string, string>
        {
            ["已過期"] = app.Cloudflare.Sign(change: Expire),
            ["沒有期限"] = app.Cloudflare.Sign(change: p => p.Remove("exp")),
            ["尚未生效"] = app.Cloudflare.Sign(change: p => p["nbf"] = future),
            ["其他團隊"] = app.Cloudflare.Sign(change: p => p["iss"] = "https://other.cloudflareaccess.com"),
            ["其他應用程式"] = app.Cloudflare.Sign("aud-other"),
            ["其他帳號"] = app.Cloudflare.Sign(change: p => p["email"] = "someone@example.com"),
            ["沒有帳號"] = app.Cloudflare.Sign(change: p => p.Remove("email")),
            ["其他金鑰"] = app.Cloudflare.Sign(key: otherKey),
            ["未簽章"] = app.Cloudflare.Unsigned(),
            ["非憑證"] = "garbage",
        };
        Assert.Equal(HttpStatusCode.OK, (await app.ViaCloudflare(app.Cloudflare.Sign()).GetAsync("/api/tasks")).StatusCode);
        foreach (var (reason, assertion) in assertions)
        {
            var http = app.ViaCloudflare(assertion);
            Assert.True(HttpStatusCode.Unauthorized == (await http.GetAsync("/api/tasks")).StatusCode, reason);
            Assert.True(HttpStatusCode.Unauthorized == (await http.PostAsync("/mcp", null)).StatusCode, reason);
        }

        var header = app.WithToken(null);
        header.DefaultRequestHeaders.Add("Cf-Access-Authenticated-User-Email", FakeCloudflare.Email);
        Assert.Equal(HttpStatusCode.Unauthorized, (await header.GetAsync("/api/tasks")).StatusCode);
    }

    [Fact]
    public async Task 唯讀登入可讀取但不可寫入()
    {
        using var app = new TestApp(Remote, RemoteViewer);
        var viewer = app.ViaCloudflare(app.Cloudflare.Sign("aud-viewer"));
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/tasks")).StatusCode);
        await app.Create("x", expect: HttpStatusCode.Forbidden, http: viewer);
        await using var mcp = await TestApp.Mcp(viewer);
        Assert.DoesNotContain(await mcp.ListToolsAsync(), tool => tool.Name == "create_task");
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM Tasks"));
    }

    [Fact]
    public async Task 登入未對應客戶端時仍可使用具名_token()
    {
        // 以 Cloudflare 服務憑證通過通道的客戶端沒有信箱，由自己的 token 決定身分
        using var app = new TestApp(Remote, TestApp.Claude);
        var http = app.ViaCloudflare(app.Cloudflare.Sign(change: p => p.Remove("email")), TestApp.Claude.Token);
        await app.Create("繳費", http: http);
        Assert.Equal("claude", app.Sql<string>("SELECT Client FROM TaskEvents"));
    }

    [Fact]
    public async Task 撤銷登入客戶端不影響_token_客戶端_反之亦然()
    {
        using var app = new TestApp(Remote, TestApp.Claude);
        await app.Remove("chatgpt-remote");
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.ViaCloudflare(app.Cloudflare.Sign()).GetAsync("/api/tasks")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.As(TestApp.Claude).GetAsync("/api/tasks")).StatusCode);

        using var other = new TestApp(Remote, TestApp.Claude);
        await other.Remove("claude");
        Assert.Equal(HttpStatusCode.OK, (await other.ViaCloudflare(other.Cloudflare.Sign()).GetAsync("/api/tasks")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.As(TestApp.Claude).GetAsync("/api/tasks")).StatusCode);
    }

    [Fact]
    public async Task Cloudflare_換金鑰後自動恢復()
    {
        using var app = new TestApp(Remote);
        Assert.Equal(HttpStatusCode.OK, (await app.ViaCloudflare(app.Cloudflare.Sign()).GetAsync("/api/tasks")).StatusCode);
        app.Cloudflare.RotateKey();
        var http = app.ViaCloudflare(app.Cloudflare.Sign());
        var recovered = false;
        for (var attempt = 0; attempt < 20 && !recovered; attempt++, await Task.Delay(100))
            recovered = (await http.GetAsync("/api/tasks")).StatusCode == HttpStatusCode.OK;
        Assert.True(recovered);
    }

    [Fact]
    public async Task 無法取得公鑰時拒絕登入_不影響_token_且恢復後可用()
    {
        using var app = new TestApp(Remote, TestApp.Claude);
        app.Cloudflare.Down = true;
        var remote = app.ViaCloudflare(app.Cloudflare.Sign());
        Assert.Equal(HttpStatusCode.Unauthorized, (await remote.GetAsync("/api/tasks")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.As(TestApp.Claude).GetAsync("/api/tasks")).StatusCode);
        app.Cloudflare.Down = false;
        Assert.Equal(HttpStatusCode.OK, (await remote.GetAsync("/api/tasks")).StatusCode);
    }

    [Theory]
    [InlineData("", "aud-1", "me@example.com", "", "NextCueX:CloudflareTeam")]
    [InlineData("https://example.cloudflareaccess.com", "aud-1", "me@example.com", "", "NextCueX:CloudflareTeam")]
    [InlineData("example.com", "aud-1", "me@example.com", "", "NextCueX:CloudflareTeam")]
    [InlineData("example.cloudflareaccess.com.evil.com", "aud-1", "me@example.com", "", "NextCueX:CloudflareTeam")]
    [InlineData("example.cloudflareaccess.com", "aud-1", "", "", "NextCueX:Clients:1")]
    [InlineData("example.cloudflareaccess.com", "", "me@example.com", "", "NextCueX:Clients:1")]
    [InlineData("example.cloudflareaccess.com", "aud-1", "me@example.com", "secret-1", "NextCueX:Clients:1")] // 兩種驗證並存時無法單獨撤銷
    [InlineData("example.cloudflareaccess.com", "aud-0", "me@example.com", "", "NextCueX:Clients:1")]          // 應用程式重複，無法分辨客戶端
    public void 登入設定有誤時拒絕啟動(string team, string audience, string email, string token, string location)
    {
        var error = TestApp.StartupFailure(
            ("NextCueX:CloudflareTeam", team),
            ("NextCueX:Clients:0:Name", "a"), ("NextCueX:Clients:0:CloudflareAudience", "aud-0"),
            ("NextCueX:Clients:0:CloudflareEmail", "me@example.com"), ("NextCueX:Clients:0:Access", "ReadWrite"),
            ("NextCueX:Clients:1:Name", "b"), ("NextCueX:Clients:1:CloudflareAudience", audience),
            ("NextCueX:Clients:1:CloudflareEmail", email), ("NextCueX:Clients:1:Token", token), ("NextCueX:Clients:1:Access", "ReadOnly"));
        Assert.Contains(location, error.Message);
        Assert.DoesNotContain("secret-", error.ToString());
    }

    [Fact]
    public async Task 每個客戶端每分鐘最多_120_次_互不影響()
    {
        using var app = new TestApp(Remote, TestApp.Claude);
        var remote = app.ViaCloudflare(app.Cloudflare.Sign());
        var anonymous = app.WithToken(null);
        for (var i = 0; i < 120; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await remote.GetAsync("/api/tasks")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/tasks")).StatusCode);
        }
        var limited = await app.Send(HttpMethod.Get, "/api/tasks", expect: HttpStatusCode.TooManyRequests, http: remote);
        Assert.Equal("RATE_LIMITED", (string?)limited["code"]);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await remote.PostAsync("/mcp", null)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await anonymous.GetAsync("/api/tasks")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await app.As(TestApp.Claude).GetAsync("/api/tasks")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/health")).StatusCode);
    }

    [Fact]
    public async Task 日誌不含登入憑證與信箱()
    {
        using var app = new TestApp(Remote);
        var assertion = app.Cloudflare.Sign();
        await app.ViaCloudflare(assertion).GetAsync("/api/tasks");
        var rejected = app.Cloudflare.Sign(change: p => p["email"] = "someone@example.com");
        await app.ViaCloudflare(rejected).GetAsync("/api/tasks");
        var expired = app.Cloudflare.Sign(change: Expire);
        await app.ViaCloudflare(expired).GetAsync("/api/tasks");
        foreach (var secret in new[] { assertion, rejected, expired }.SelectMany(a => a.Split('.')[1..]).Append("@example.com"))
            Assert.DoesNotContain(secret, app.Logs.Text);
    }
}
