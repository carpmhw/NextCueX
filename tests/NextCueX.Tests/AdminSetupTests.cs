using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace NextCueX.Tests;

/// <summary>沒有管理員時，以日誌中的設定碼在後台建立。</summary>
public class AdminSetupTests
{
    /// <summary>送出設定請求並核對狀態碼。</summary>
    static Task<JsonNode> Setup(AdminSession session, string? code, string? password = TestApp.AdminPassword, HttpStatusCode expect = HttpStatusCode.NoContent) =>
        session.Send(HttpMethod.Post, "/setup", new { code, password }, expect);

    /// <summary>目前的管理員數量。</summary>
    static int Admins(TestApp app) => app.Sql<int>("SELECT COUNT(*) FROM AdminUsers");

    [Fact]
    public async Task 全新安裝不需客戶端設定即可啟動_建立管理員後新增第一個_Client()
    {
        using var app = TestApp.ForSetup(fresh: true);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.As(TestApp.ChatGpt).GetAsync("/api/tasks")).StatusCode);
        var session = new AdminSession(app);
        var state = await session.Get("/session");
        Assert.True((bool)state["setupRequired"]!);
        Assert.False((bool)state["signedIn"]!);

        await Setup(session, app.SetupCode);
        state = await session.Get("/session");
        Assert.False((bool)state["setupRequired"]!);
        Assert.True((bool)state["signedIn"]!);
        var created = await session.Send(HttpMethod.Post, "/clients", new { requestId = "r", name = "claude", auth = "Bearer" }, HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.OK, (await app.WithToken((string?)created["token"]).GetAsync("/api/tasks")).StatusCode);

        app.RestartWithoutClients();
        await new AdminSession(app).Login();
        Assert.Equal("ImportClients|OK,Initialize|OK,CreateClient|OK,Login|OK", app.Sql<string>(
            "SELECT group_concat(Action || '|' || Result) FROM (SELECT * FROM AuditEntries ORDER BY Id)"));
    }

    [Fact]
    public async Task 既有資料庫尚未匯入_Client_時仍拒絕啟動且不變更資料()
    {
        using var app = TestApp.ForSetup();
        await app.Add("既有待辦");
        app.Release();
        app.Execute("DELETE FROM ClientSetups");
        var error = Assert.ThrowsAny<InvalidOperationException>(app.RestartWithoutClients);
        Assert.Contains("NextCueX:Clients", error.Message);
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM ClientSetups"));
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM Tasks"));
        Assert.Equal(4, app.Sql<int>("SELECT COUNT(*) FROM Clients"));
    }

    [Fact]
    public void 啟用後台但客戶端設定只留空_token_時仍拒絕啟動()
    {
        using var app = TestApp.ForSetup(fresh: true);
        app.Release();
        File.Delete(app.DatabasePath);
        app.Settings = [.. app.Settings, ("NextCueX:Clients:0:Name", "claude"), ("NextCueX:Clients:0:Token", ""), ("NextCueX:Clients:0:Access", "ReadWrite")];
        Assert.Contains("缺少 token", Assert.ThrowsAny<InvalidOperationException>(app.RestartWithoutClients).Message);
        Assert.False(File.Exists(app.DatabasePath));
    }

    [Fact]
    public async Task 設定碼每次啟動更換_建立後不再產生_也不留在檔案中()
    {
        using var app = TestApp.ForSetup();
        var old = app.SetupCode!;
        app.Restart();
        var code = app.SetupCode!;
        Assert.NotEqual(old, code);
        var session = new AdminSession(app);
        Assert.Equal("SETUP_CODE_INVALID", (string?)(await Setup(session, old, expect: HttpStatusCode.BadRequest))["code"]);
        await Setup(session, code);
        await app.Dispatch();

        app.Restart();
        Assert.Equal(code, app.SetupCode); // 日誌沒有出現新的設定碼
        Assert.False((bool)(await new AdminSession(app).Get("/session"))["setupRequired"]!);
        app.Release();
        var files = string.Concat(Directory.GetFiles(Path.GetDirectoryName(app.DatabasePath)!, "*", SearchOption.AllDirectories)
            .Select(f => System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(f))));
        foreach (var secret in new[] { code, code.Replace("-", ""), TestApp.AdminPassword })
            Assert.DoesNotContain(secret, files);
        Assert.DoesNotContain(TestApp.AdminPassword, app.Logs.Text);
    }

    [Fact]
    public async Task 設定碼或密碼無效時不建立_修正後可完成_輸入時忽略大小寫與分隔()
    {
        using var app = TestApp.ForSetup();
        var session = new AdminSession(app);
        var wrong = await Setup(session, "AAAA-AAAA-AAAA", expect: HttpStatusCode.BadRequest);
        Assert.Equal("SETUP_CODE_INVALID", (string?)wrong["code"]);
        Assert.DoesNotContain(app.SetupCode!, wrong.ToJsonString());
        await Setup(session, null, expect: HttpStatusCode.BadRequest);
        Assert.Equal("PASSWORD_INVALID", (string?)(await Setup(session, app.SetupCode, "1234567", HttpStatusCode.BadRequest))["code"]);
        Assert.Equal(0, Admins(app));
        await session.Get("/clients", HttpStatusCode.Unauthorized);

        await Setup(session, $" {app.SetupCode!.ToLowerInvariant().Replace('-', ' ')} ");
        await session.Get("/clients");
        Assert.Equal("SETUP_CODE_INVALID,SETUP_CODE_INVALID,PASSWORD_INVALID,OK", app.Sql<string>(
            "SELECT group_concat(Result) FROM (SELECT * FROM AuditEntries WHERE Action='Initialize' ORDER BY Id)"));
    }

    [Fact]
    public async Task 一分鐘內第六次設定受限_即使設定碼正確()
    {
        using var app = TestApp.ForSetup();
        var session = new AdminSession(app);
        for (var i = 0; i < 5; i++)
            await Setup(session, "AAAA-AAAA-AAAA", expect: HttpStatusCode.BadRequest);
        Assert.Equal("RATE_LIMITED", (string?)(await Setup(session, app.SetupCode, expect: HttpStatusCode.TooManyRequests))["code"]);
        Assert.Equal(0, Admins(app));
    }

    [Fact]
    public async Task 同時送出只有一個成功_已有管理員時密碼不變()
    {
        using var app = TestApp.ForSetup();
        var code = app.SetupCode;
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(async i =>
        {
            using var response = await Post(app, code, $"password-number-{i}");
            return (i, response.StatusCode);
        }));
        var winner = Assert.Single(results, r => r.StatusCode == HttpStatusCode.NoContent).i;
        Assert.All(results.Where(r => r.i != winner), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        Assert.Equal(1, Admins(app));
        await new AdminSession(app).Login($"password-number-{winner}");
    }

    [Fact]
    public async Task 已用主機命令建立管理員時不接受設定請求()
    {
        using var app = TestApp.ForAdmin();
        Assert.Null(app.SetupCode);
        Assert.Equal("SETUP_COMPLETED", (string?)(await Setup(new(app), "AAAA-AAAA-AAAA", "another-password", HttpStatusCode.Conflict))["code"]);
        await new AdminSession(app).Login();
    }

    [Fact]
    public async Task 只接受後台入口與同源且附防偽權杖的請求()
    {
        using var app = TestApp.ForSetup();
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(app, app.SetupCode, csrf: false)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(app, app.SetupCode, origin: "https://evil.example")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(app, app.SetupCode, forwarded: true)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Browser(app.PageUrl).PostAsJsonAsync("/admin/api/setup",
            new { code = app.SetupCode, password = TestApp.AdminPassword })).StatusCode);
        Assert.Equal(0, Admins(app));
        Assert.Equal(HttpStatusCode.NoContent, (await Post(app, app.SetupCode)).StatusCode);
    }

    /// <summary>以新的瀏覽器送出設定請求，可刻意缺少某項條件。</summary>
    static async Task<HttpResponseMessage> Post(TestApp app, string? code, string password = TestApp.AdminPassword,
        bool csrf = true, string? origin = null, bool forwarded = false)
    {
        var http = app.Browser();
        var token = JsonNode.Parse(await http.GetStringAsync("/admin/api/session"))!["csrfToken"]!;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/api/setup") { Content = JsonContent.Create(new { code, password }) };
        request.Headers.Add("Origin", origin ?? app.AdminUrl);
        if (csrf)
            request.Headers.Add("X-CSRF-Token", (string?)token);
        if (forwarded)
            request.Headers.Add("X-Forwarded-For", "127.0.0.1");
        return await http.SendAsync(request);
    }
}
