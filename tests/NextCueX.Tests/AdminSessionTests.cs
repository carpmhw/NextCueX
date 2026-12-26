using System.Net;
using System.Net.Http.Json;

namespace NextCueX.Tests;

/// <summary>管理員登入、改密、登出與防偽。</summary>
public class AdminSessionTests
{
    const string NewPassword = "更換後的密碼-staple";

    /// <summary>以自訂標頭送出登入，用來測試缺少或錯誤的防偽條件。</summary>
    static async Task<HttpStatusCode> RawLogin(HttpClient http, string? origin, string? csrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/api/login") { Content = JsonContent.Create(new { password = TestApp.AdminPassword }) };
        if (origin is not null)
            request.Headers.Add("Origin", origin);
        if (csrf is not null)
            request.Headers.Add("X-CSRF-Token", csrf);
        return (await http.SendAsync(request)).StatusCode;
    }

    [Fact]
    public async Task 未登入只能使用登入流程_登入後可管理_登出立即失效()
    {
        using var app = TestApp.ForAdmin();
        var session = new AdminSession(app);
        Assert.False((bool)(await session.Get("/session"))["signedIn"]!);
        foreach (var path in new[] { "/clients", "/audit" })
            Assert.Equal("UNAUTHORIZED", (string?)(await session.Get(path, HttpStatusCode.Unauthorized))["code"]);
        await session.Send(HttpMethod.Post, "/clients", new { requestId = "r", name = "x", auth = "Bearer" }, HttpStatusCode.Unauthorized);
        await session.Send(HttpMethod.Post, "/logout", null, HttpStatusCode.Unauthorized);

        Assert.Equal("LOGIN_FAILED", (string?)(await session.Login("wrong-password", HttpStatusCode.BadRequest))["code"]);
        await session.Get("/clients", HttpStatusCode.Unauthorized);
        await session.Login();
        Assert.True((bool)(await session.Get("/session"))["signedIn"]!);
        await session.Get("/clients");
        await session.Send(HttpMethod.Post, "/logout", null, HttpStatusCode.NoContent);
        await session.Get("/clients", HttpStatusCode.Unauthorized);
        Assert.Equal("Initialize|OK,Login|LOGIN_FAILED,Login|OK,Logout|OK", app.Sql<string>(
            "SELECT group_concat(Action || '|' || Result) FROM (SELECT * FROM AuditEntries WHERE Target='admin' ORDER BY Id)"));
    }

    [Fact]
    public async Task 登出後重放原_Cookie_無效_不影響其他工作階段()
    {
        using var app = TestApp.ForAdmin();
        var (first, second) = (await AdminSession.SignedIn(app), await AdminSession.SignedIn(app));
        await first.Send(HttpMethod.Post, "/logout", null, HttpStatusCode.NoContent);
        await first.Get("/clients", HttpStatusCode.Unauthorized);
        await second.Get("/clients");
    }

    [Fact]
    public async Task 一分鐘內第六次登入受限_且不影響待辦存取()
    {
        using var app = TestApp.ForAdmin();
        var session = new AdminSession(app);
        for (var i = 0; i < 5; i++)
            await session.Login("wrong-password", HttpStatusCode.BadRequest);
        Assert.Equal("RATE_LIMITED", (string?)(await session.Login(expect: HttpStatusCode.TooManyRequests))["code"]);
        await session.Get("/clients", HttpStatusCode.Unauthorized);
        Assert.Equal(HttpStatusCode.OK, (await app.Http.GetAsync("/api/tasks")).StatusCode);
        Assert.Equal(5, app.Sql<int>("SELECT COUNT(*) FROM AuditEntries WHERE Action='Login'"));
    }

    [Fact]
    public async Task 缺少防偽權杖或來自其他網站的登入與異動都拒絕_也不占用登入次數()
    {
        using var app = TestApp.ForAdmin();
        var session = new AdminSession(app);
        var csrf = (string?)(await session.Get("/session"))["csrfToken"];
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.BadRequest, await RawLogin(session.Http, app.AdminUrl, null));
            Assert.Equal(HttpStatusCode.BadRequest, await RawLogin(session.Http, app.AdminUrl, "forged"));
            foreach (var origin in new[] { "https://evil.example", app.PageUrl, "null", null })
                Assert.Equal(HttpStatusCode.Forbidden, await RawLogin(session.Http, origin, csrf));
        }
        await session.Get("/clients", HttpStatusCode.Unauthorized);
        await session.Login();

        using var forged = new HttpRequestMessage(HttpMethod.Post, "/admin/api/clients") { Content = JsonContent.Create(new { requestId = "r", name = "x", auth = "Bearer" }) };
        forged.Headers.Add("Origin", app.AdminUrl);
        forged.Headers.Add("X-CSRF-Token", csrf); // 登入前取得的權杖不可用於登入後
        Assert.Equal(HttpStatusCode.BadRequest, (await session.Http.SendAsync(forged)).StatusCode);
        Assert.Equal(4, app.Sql<int>("SELECT COUNT(*) FROM Clients"));
    }

    [Fact]
    public async Task 閒置三十分鐘後失效_持續操作則延長()
    {
        using var app = TestApp.ForAdmin();
        var session = await AdminSession.SignedIn(app);
        for (var i = 0; i < 3; i++)
        {
            app.Clock.Now = app.Clock.Now.AddMinutes(29);
            await session.Get("/clients");
        }
        // 上一次操作在前半段，仍從該次重新計算
        app.Clock.Now = app.Clock.Now.AddMinutes(5);
        await session.Get("/clients");
        app.Clock.Now = app.Clock.Now.AddMinutes(29);
        await session.Get("/clients");
        app.Clock.Now = app.Clock.Now.AddMinutes(30).AddSeconds(1);
        await session.Get("/clients", HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task 修改密碼須驗證目前密碼_成功後撤銷全部工作階段()
    {
        using var app = TestApp.ForAdmin();
        var (first, second) = (await AdminSession.SignedIn(app), await AdminSession.SignedIn(app));
        var wrong = await first.Send(HttpMethod.Post, "/password", new { currentPassword = "wrong-password", newPassword = NewPassword }, HttpStatusCode.BadRequest);
        Assert.Equal("PASSWORD_MISMATCH", (string?)wrong["code"]);
        var weak = await first.Send(HttpMethod.Post, "/password", new { currentPassword = TestApp.AdminPassword, newPassword = "1234567" }, HttpStatusCode.BadRequest);
        Assert.Equal("PASSWORD_INVALID", (string?)weak["code"]);
        await second.Get("/clients");

        await first.Send(HttpMethod.Post, "/password", new { currentPassword = TestApp.AdminPassword, newPassword = NewPassword }, HttpStatusCode.NoContent);
        await first.Get("/clients", HttpStatusCode.Unauthorized);
        await second.Get("/clients", HttpStatusCode.Unauthorized);
        await first.Login(expect: HttpStatusCode.BadRequest);
        await first.Login(NewPassword);
        Assert.Equal("ChangePassword|PASSWORD_MISMATCH,ChangePassword|PASSWORD_INVALID,ChangePassword|OK", app.Sql<string>(
            "SELECT group_concat(Action || '|' || Result) FROM (SELECT * FROM AuditEntries WHERE Action='ChangePassword' ORDER BY Id)"));
    }

    [Fact]
    public async Task 重新啟動與離線復原後舊工作階段失效()
    {
        using var app = TestApp.ForAdmin();
        var session = await AdminSession.SignedIn(app);
        app.Restart();
        await session.Get("/clients", HttpStatusCode.Unauthorized);
        app.Release();
        Assert.Equal(0, app.Admin(["admin-password", "-"], NewPassword).Code);
        app.Restart();
        await session.Login(expect: HttpStatusCode.BadRequest);
        await session.Login(NewPassword);
    }

    [Fact]
    public async Task 一般_Client_憑證沒有管理權()
    {
        using var app = TestApp.ForAdmin();
        var session = new AdminSession(app);
        session.Http.DefaultRequestHeaders.Authorization = new("Bearer", TestApp.ChatGpt.Token);
        await session.Get("/clients", HttpStatusCode.Unauthorized);
        await session.Send(HttpMethod.Post, "/clients", new { requestId = "r", name = "x", auth = "Bearer" }, HttpStatusCode.Unauthorized);
        Assert.Null((await app.Client("chatgpt")).LastAccessAtUtc);
    }

    [Fact]
    public async Task 驗證舊密碼期間完成改密_該次登入不可留下有效的工作階段()
    {
        using var app = TestApp.ForAdmin();
        var session = new AdminSession(app);
        await session.Get("/session");
        Task login;
        using (var other = app.Hold()) // 登入通過驗證後，會停在寫入紀錄，等待這個交易結束
        {
            using var change = other.CreateCommand();
            change.CommandText = "BEGIN IMMEDIATE";
            change.ExecuteNonQuery();
            login = session.Login();
            await Task.WhenAny(login, Task.Delay(1500));
            change.CommandText = "UPDATE AdminUsers SET SecurityStamp='changed', PasswordHash='changed'; COMMIT";
            change.ExecuteNonQuery();
        }
        await login;
        await session.Get("/clients", HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task 改密無法留下紀錄時_密碼與工作階段都不變()
    {
        using var app = TestApp.ForAdmin();
        var session = await AdminSession.SignedIn(app);
        app.Execute("CREATE TRIGGER fail BEFORE INSERT ON AuditEntries BEGIN SELECT RAISE(ABORT, 'full'); END");
        await session.Send(HttpMethod.Post, "/password", new { currentPassword = TestApp.AdminPassword, newPassword = NewPassword }, HttpStatusCode.InternalServerError);
        app.Execute("DROP TRIGGER fail");
        await session.Get("/clients");
        await new AdminSession(app).Login();
    }
}
