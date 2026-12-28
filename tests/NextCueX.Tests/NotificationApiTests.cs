using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace NextCueX.Tests;

/// <summary>通知設定的管理 API：權限邊界、欄位錯誤與測試端點。</summary>
public class NotificationApiTests
{
    static object Settings(int version = 0, string url = "http://ntfy", string? token = FakeNtfy.Token, string? requestId = null) =>
        new { requestId = requestId ?? TestApp.NewId(), expectedVersion = version, enabled = true, url, topic = "todo", token, accessEnabled = false };

    static object Test(int version, string? requestId = null) => new { requestId = requestId ?? TestApp.NewId(), expectedVersion = version };

    [Fact]
    public async Task 儲存後重讀一致且不含憑證_公開埠的提醒隨即可用()
    {
        using var app = TestApp.ForAdmin();
        var session = await AdminSession.SignedIn(app);
        Assert.Equal("""{"version":0,"enabled":false,"accessEnabled":false,"hasToken":false,"hasAccessClientId":false,"hasAccessClientSecret":false,"isolated":false}""",
            (await session.Get("/notifications")).ToJsonString());
        var saved = await session.Send(HttpMethod.Patch, "/notifications", Settings(requestId: "r1"));
        Assert.Equal(saved.ToJsonString(), (await session.Send(HttpMethod.Patch, "/notifications", Settings(requestId: "r1"))).ToJsonString());
        Assert.Equal("""{"version":1,"enabled":true,"url":"http://ntfy","topic":"todo","accessEnabled":false,"hasToken":true,"hasAccessClientId":false,"hasAccessClientSecret":false,"isolated":false}""",
            (await session.Get("/notifications")).ToJsonString());
        await app.Send(HttpMethod.Post, "/api/reminders", new { requestId = "r2", taskId = await app.Add("備份"), remindAt = "2026-12-23T08:00:00+08:00" }, HttpStatusCode.Created);
        var entry = (await session.Get("/audit?limit=1"))["items"]![0]!;
        Assert.Equal("UpdateNotifications 通知設定 OK", $"{entry["action"]} {entry["target"]} {entry["result"]}");
        Assert.DoesNotContain(FakeNtfy.Token, entry.ToJsonString() + app.Logs.Text);
    }

    [Fact]
    public async Task 錯誤指出欄位_過期版本回_409_都不覆蓋()
    {
        using var app = TestApp.ForAdmin();
        var session = await AdminSession.SignedIn(app);
        async Task Rejects(string code, object body, HttpStatusCode status = HttpStatusCode.BadRequest) =>
            Assert.Equal(code, (string?)(await session.Send(HttpMethod.Patch, "/notifications", body, status))["code"]);
        await Rejects("NOTIFY_URL_INVALID", Settings(url: "http://8.8.8.8"));
        await Rejects("NOTIFY_TOKEN_INVALID", Settings(token: null));
        await Rejects("VALIDATION_FAILED", new { requestId = "r1", expectedVersion = 0, headers = "X-Any: 1" });
        await session.Send(HttpMethod.Patch, "/notifications", Settings());
        await Rejects("VERSION_CONFLICT", Settings(url: "http://other"), HttpStatusCode.Conflict);
        Assert.Equal("http://ntfy", (string?)(await session.Get("/notifications"))["url"]);
    }

    [Fact]
    public async Task 未登入_缺少防偽權杖_一般_Client_與公開埠都不可使用_也不外連()
    {
        using var app = TestApp.ForAdmin();
        await app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        var visitor = new AdminSession(app);
        var session = await AdminSession.SignedIn(app);
        (HttpMethod Method, string Path, object? Body)[] calls =
        [
            (HttpMethod.Get, "/notifications", null), (HttpMethod.Patch, "/notifications", Settings(1, "http://other")),
            (HttpMethod.Post, "/notifications/connection-test", Test(1)), (HttpMethod.Post, "/notifications/test-message", Test(1)),
        ];
        foreach (var (method, path, body) in calls)
        {
            await visitor.Send(method, path, body, HttpStatusCode.Unauthorized);
            async Task<HttpStatusCode> Call(HttpClient http, string? token, string? origin)
            {
                using var request = new HttpRequestMessage(method, "/admin/api" + path) { Content = body is null ? null : JsonContent.Create(body) };
                if (token is not null)
                    request.Headers.Authorization = new("Bearer", token);
                if (origin is not null)
                    request.Headers.Add("Origin", origin);
                return (await http.SendAsync(request)).StatusCode;
            }
            Assert.Equal(HttpStatusCode.NotFound, await Call(app.Http, null, null));
            Assert.Equal(method == HttpMethod.Get ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden, await Call(app.Browser(), TestApp.ChatGpt.Token, null));
            if (method != HttpMethod.Get)
                Assert.Equal(HttpStatusCode.BadRequest, await Call(session.Http, null, app.AdminUrl)); // 已登入但沒有防偽權杖
        }
        Assert.Empty(app.Ntfy.Requests);
        Assert.Equal(1, app.Sql<int>("SELECT Version FROM NotificationSettings"));
    }

    [Fact]
    public async Task 兩種測試回報結果_同一請求只發布一次_超過次數時拒絕()
    {
        using var app = TestApp.ForAdmin();
        await app.Configure(false, "http://ntfy", "todo", FakeNtfy.Token);
        var session = await AdminSession.SignedIn(app);
        Assert.Equal("""{"outcome":"Succeeded","version":1}""", (await session.Send(HttpMethod.Post, "/notifications/connection-test", Test(1))).ToJsonString());
        Assert.Empty(app.Ntfy.Received);
        for (var i = 0; i < 2; i++)
            Assert.Equal("Succeeded", (string?)(await session.Send(HttpMethod.Post, "/notifications/test-message", Test(1, "same")))["outcome"]);
        Assert.Single(app.Ntfy.Received);
        Assert.Equal([FakeNtfy.ExpectedUserAgent, FakeNtfy.ExpectedUserAgent], app.Ntfy.UserAgents);
        await session.Send(HttpMethod.Post, "/notifications/test-message", Test(0), HttpStatusCode.Conflict);
        for (var i = 0; i < 2; i++)
            await session.Send(HttpMethod.Post, "/notifications/test-message", Test(1));
        Assert.Equal("RATE_LIMITED", (string?)(await session.Send(HttpMethod.Post, "/notifications/test-message", Test(1), HttpStatusCode.TooManyRequests))["code"]);
        Assert.Equal(3, app.Ntfy.Received.Count);
        await session.Send(HttpMethod.Post, "/notifications/connection-test", Test(1)); // 分開計算
    }

    [Fact]
    public async Task 隔離時顯示狀態但拒絕異動()
    {
        using var app = TestApp.ForAdmin();
        await app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        app.Settings = [.. app.Settings, ("NextCueX:NotificationIsolation", "true")];
        app.Restart();
        var session = await AdminSession.SignedIn(app);
        Assert.True((bool)(await session.Get("/notifications"))["isolated"]!);
        Assert.Equal("NOTIFY_ISOLATED", (string?)(await session.Send(HttpMethod.Patch, "/notifications", Settings(1), HttpStatusCode.Conflict))["code"]);
        await session.Send(HttpMethod.Post, "/notifications/test-message", Test(1), HttpStatusCode.Conflict);
        Assert.Empty(app.Ntfy.Requests);
    }
}
