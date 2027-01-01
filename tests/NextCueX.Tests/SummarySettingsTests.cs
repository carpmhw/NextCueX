using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NextCueX.Core;
using NextCueX.Infrastructure;

namespace NextCueX.Tests;

/// <summary>摘要偏好的相容性、管理 API、預覽與試送。</summary>
public class SummarySettingsTests
{
    const string Defaults = """{"version":0,"daily":{"enabled":false,"days":["Monday","Tuesday","Wednesday","Thursday","Friday","Saturday","Sunday"],"time":"08:00","weekendTime":"08:00","skipEmpty":false},"weekly":{"enabled":false,"days":["Sunday"],"time":"20:00","skipEmpty":false},"evening":{"enabled":false,"days":["Monday","Tuesday","Wednesday","Thursday","Friday","Saturday","Sunday"],"time":"20:00","weekendTime":"20:00","skipEmpty":false},"isolated":false}""";

    static object Plan(string time = "07:30", string? weekend = "09:15", bool enabled = true, bool skipEmpty = true, params string[] days) =>
        new { enabled, days = days.Length > 0 ? days : ["Saturday", "Monday"], time, weekendTime = weekend, skipEmpty };

    static object Save(int version, object? daily = null, object? weekly = null, string? requestId = null)
    {
        var body = new Dictionary<string, object> { ["requestId"] = requestId ?? TestApp.NewId(), ["expectedVersion"] = version };
        if (daily is not null)
            body["daily"] = daily;
        if (weekly is not null)
            body["weekly"] = weekly;
        return body;
    }

    static object Test(int version, string kind = "Daily", string? requestId = null) => new { requestId = requestId ?? TestApp.NewId(), expectedVersion = version, kind };

    static async Task<(TestApp App, AdminSession Admin)> Start(bool enabled = true, params (string Key, string Value)[] settings)
    {
        var app = TestApp.ForAdmin();
        await app.Configure(enabled, "http://ntfy", "todo", FakeNtfy.Token);
        if (settings.Length > 0)
        {
            app.Settings = [.. app.Settings, .. settings];
            app.Restart();
        }
        return (app, await AdminSession.SignedIn(app));
    }

    static string Stored(TestApp app) => app.Sql<string>("SELECT Version || Daily || Weekly || Evening FROM SummarySettings");

    [Fact]
    public async Task 尚未儲存時沿用舊開關與固定時間_讀取不建立偏好()
    {
        var (app, admin) = await Start();
        using var _ = app;
        Assert.Equal(Defaults, (await admin.Get("/summaries")).ToJsonString());
        app.Settings = [.. app.Settings, ("NextCueX:Summary:Daily", "true"), ("NextCueX:Summary:Weekly", "true")];
        app.Restart();
        var view = await app.Notify(n => n.GetSummariesAsync(default));
        Assert.Equal((0, true, true, false), (view.Version, view.Daily.Enabled, view.Weekly.Enabled, view.Evening.Enabled));
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM SummarySettings"));
    }

    [Fact]
    public async Task 首次儲存後由資料庫管理_重啟與舊開關都不覆寫()
    {
        var (app, admin) = await Start(settings: ("NextCueX:Summary:Weekly", "true"));
        using var _ = app;
        var saved = await admin.Send(HttpMethod.Patch, "/summaries", Save(0, Plan(), requestId: "s1"));
        Assert.Equal("""{"enabled":true,"days":["Monday","Saturday"],"time":"07:30","weekendTime":"09:15","skipEmpty":true}""", saved["daily"]!.ToJsonString());
        Assert.Equal((1, true), ((int)saved["version"]!, (bool)saved["weekly"]!["enabled"]!)); // 沒有提供的報別沿用當時的設定
        Assert.Equal(saved.ToJsonString(), (await admin.Send(HttpMethod.Patch, "/summaries", Save(0, Plan(), requestId: "s1"))).ToJsonString());
        Assert.Equal(saved.ToJsonString(), (await admin.Get("/summaries")).ToJsonString());
        var entry = (await admin.Get("/audit?limit=1"))["items"]![0]!;
        Assert.Equal("UpdateSummaries 摘要排程 OK 版本 1；早報：啟用，週一六，平日 07:30，週末 09:15，略過空報", $"{entry["action"]} {entry["target"]} {entry["result"]} {entry["detail"]}");

        var before = Stored(app);
        app.Settings = [.. app.Settings.Where(s => !s.Key.StartsWith("NextCueX:Summary")), ("NextCueX:Summary:Daily", "false"), ("NextCueX:Summary:Weekly", "不再解析")];
        app.Restart();
        Assert.Equal(before, Stored(app));
        var view = await app.Notify(n => n.GetSummariesAsync(default));
        Assert.Equal((1, true, true), (view.Version, view.Daily.Enabled, view.Weekly.Enabled));
        Assert.Contains(app.Logs.Lines, l => l.Contains("NextCueX:Summary") && l.Contains("請移除"));
    }

    [Fact]
    public void 尚未儲存時舊開關無法辨識_在寫入前拒絕啟動()
    {
        using var app = TestApp.NotStarted();
        app.Settings = [("NextCueX:Ntfy:Url", "http://ntfy"), ("NextCueX:Ntfy:Topic", "todo"), ("NextCueX:Ntfy:Token", FakeNtfy.Token), ("NextCueX:Summary:Daily", "yes")];
        Assert.ThrowsAny<InvalidOperationException>(() => app.Restart());
        Assert.False(File.Exists(app.DatabasePath));
    }

    [Fact]
    public async Task 無效內容不覆寫_過期版本回_409()
    {
        var (app, admin) = await Start();
        using var _ = app;
        await admin.Send(HttpMethod.Patch, "/summaries", Save(0, Plan()));
        var before = Stored(app);
        async Task Rejects(string code, object body, HttpStatusCode status = HttpStatusCode.BadRequest) =>
            Assert.Equal(code, (string?)(await admin.Send(HttpMethod.Patch, "/summaries", body, status))["code"]);
        foreach (var time in new[] { "24:00", "8:00", "08:00:30", "", "早上" })
            await Rejects("VALIDATION_FAILED", Save(1, Plan(time)));
        await Rejects("SUMMARY_DAYS_INVALID", Save(1, new { enabled = true, days = Array.Empty<string>(), time = "08:00", weekendTime = "08:00", skipEmpty = false }));
        await Rejects("SUMMARY_DAYS_INVALID", Save(1, weekly: Plan(weekend: null, days: ["Monday", "Friday"])));
        await Rejects("VALIDATION_FAILED", Save(1, Plan(days: "Funday")));
        await Rejects("VALIDATION_FAILED", Save(1, weekly: Plan(days: "Monday"))); // 週報只有一個時間
        await Rejects("VALIDATION_FAILED", Save(1, new { enabled = true, days = new[] { "Monday" }, skipEmpty = false })); // 缺少時間不可當成零時
        await Rejects("VALIDATION_FAILED", Save(1, new { enabled = true, days = (string[]?)null, time = "08:00", skipEmpty = false }));
        await Rejects("VALIDATION_FAILED", Save(1)); // 沒有變更
        await Rejects("VALIDATION_FAILED", Save(1, Plan()));
        await Rejects("VERSION_CONFLICT", Save(0, Plan("06:00")), HttpStatusCode.Conflict);
        Assert.Equal(before, Stored(app));
        Assert.Equal("VERSION_CONFLICT", (string?)(await admin.Get("/audit?limit=1"))["items"]![0]!["result"]);

        // 停用時可以沒有選星期
        await admin.Send(HttpMethod.Patch, "/summaries", Save(1, new { enabled = false, days = Array.Empty<string>(), time = "08:00", skipEmpty = false }));
        Assert.Equal("08:00", (string?)(await admin.Get("/summaries"))["daily"]!["weekendTime"]); // 省略時與平日相同
    }

    [Fact]
    public async Task 偏好與紀錄一起提交_無法記錄時不儲存()
    {
        using var app = TestApp.WithReminders();
        app.Execute("CREATE TRIGGER fail BEFORE INSERT ON AuditEntries BEGIN SELECT RAISE(ABORT, 'full'); END");
        await Assert.ThrowsAnyAsync<Exception>(() => app.Schedule(evening: new() { Enabled = true, Days = [DayOfWeek.Monday], Time = new(20, 0), SkipEmpty = false }));
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM SummarySettings"));
    }

    [Fact]
    public async Task 未登入_缺少防偽權杖_Client_與公開埠都不可使用_也不外連()
    {
        var (app, session) = await Start();
        using var _ = app;
        var visitor = new AdminSession(app);
        (HttpMethod Method, string Path, object? Body)[] calls =
        [
            (HttpMethod.Get, "/summaries", null), (HttpMethod.Get, "/summaries/next", null), (HttpMethod.Get, "/summaries/Daily/preview", null),
            (HttpMethod.Patch, "/summaries", Save(0, Plan())), (HttpMethod.Post, "/summaries/test-message", Test(1)),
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
            {
                Assert.Equal(HttpStatusCode.BadRequest, await Call(session.Http, null, app.AdminUrl));
                Assert.Equal(HttpStatusCode.Forbidden, await Call(session.Http, null, "https://evil.example.com"));
            }
        }
        Assert.Empty(app.Ntfy.Requests);
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM SummarySettings"));
    }

    [Fact]
    public async Task 隔離時可查詢與預覽_不可修改與試送()
    {
        var (app, admin) = await Start(settings: ("NextCueX:NotificationIsolation", "true"));
        using var _ = app;
        Assert.True((bool)(await admin.Get("/summaries"))["isolated"]!);
        Assert.True((bool)(await admin.Get("/summaries/next"))["isolated"]!);
        await admin.Get("/summaries/Evening/preview");
        Assert.Equal("NOTIFY_ISOLATED", (string?)(await admin.Send(HttpMethod.Patch, "/summaries", Save(0, Plan()), HttpStatusCode.Conflict))["code"]);
        Assert.Equal("NOTIFY_ISOLATED", (string?)(await admin.Send(HttpMethod.Post, "/summaries/test-message", Test(1), HttpStatusCode.Conflict))["code"]);
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM SummarySettings"));
        Assert.Empty(app.Ntfy.Requests);
    }

    [Fact]
    public async Task 下一時段的回應內容()
    {
        var (app, admin) = await Start();
        using var _ = app;
        await admin.Send(HttpMethod.Patch, "/summaries", Save(0, Plan()));
        Assert.Equal("""{"asOfUtc":"2026-12-22T01:00:00Z","timeZone":"Asia/Taipei","enabled":true,"isolated":false,"items":[{"kind":"Daily","enabled":true,"nextAtUtc":"2026-12-26T01:15:00Z","due":false,"periodHandled":false},{"kind":"Weekly","enabled":false,"due":false,"periodHandled":false},{"kind":"Evening","enabled":false,"due":false,"periodHandled":false}]}""",
            (await admin.Get("/summaries/next")).ToJsonString());
    }

    [Fact]
    public async Task 預覽只有期間_筆數與略過判斷_不含標題也不外連()
    {
        var (app, admin) = await Start();
        using var _ = app;
        Assert.Equal("""{"kind":"Daily","date":"2026-12-22","from":"2026-12-22","to":"2026-12-22","groups":[],"total":0,"skipEmpty":false}""", (await admin.Get("/summaries/Daily/preview")).ToJsonString(TodoJson.Options));
        await admin.Send(HttpMethod.Patch, "/summaries", Save(0, Plan()));
        Assert.True((bool)(await admin.Get("/summaries/Daily/preview"))["skipEmpty"]!);
        await app.Add("機密標題", new { dueDate = "2026-12-22" });
        await app.Add("機密下週", new { dueDate = "2026-12-30" });
        await app.SetStatus(await app.Add("機密完成"), 1, "Done");
        Assert.Equal("""{"kind":"Daily","date":"2026-12-22","from":"2026-12-22","to":"2026-12-22","groups":[{"label":"期間內到期","count":1}],"total":1,"skipEmpty":true}""", (await admin.Get("/summaries/Daily/preview")).ToJsonString(TodoJson.Options));
        Assert.Equal("""{"kind":"Weekly","date":"2026-12-22","from":"2026-12-28","to":"2027-01-03","groups":[{"label":"逾期","count":1},{"label":"期間內到期","count":1}],"total":2,"skipEmpty":false}""", (await admin.Get("/summaries/Weekly/preview")).ToJsonString(TodoJson.Options));
        Assert.Equal("""{"kind":"Evening","date":"2026-12-22","from":"2026-12-22","to":"2026-12-22","groups":[{"label":"當日完成","count":1},{"label":"當日到期未完成","count":1}],"total":2,"skipEmpty":false}""", (await admin.Get("/summaries/Evening/preview")).ToJsonString(TodoJson.Options));
        foreach (var kind in new[] { "Reminder", "Missed", "daily", "9" })
            await admin.Get($"/summaries/{kind}/preview", HttpStatusCode.BadRequest);
        Assert.Empty(app.Ntfy.Requests);
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM Deliveries"));
    }

    [Theory]
    [InlineData("Daily", "早報")]
    [InlineData("Weekly", "週報")]
    [InlineData("Evening", "晚間回顧")]
    public async Task 試送只發一則標明測試的模擬內容_不占正式期別(string kind, string name)
    {
        var (app, admin) = await Start();
        using var _ = app;
        await app.Add("機密標題", new { dueDate = "2026-12-22" });
        for (var i = 0; i < 2; i++)
            Assert.Equal("""{"outcome":"Succeeded","version":1}""", (await admin.Send(HttpMethod.Post, "/summaries/test-message", Test(1, kind, "same"))).ToJsonString());
        var message = Assert.Single(app.Ntfy.Received);
        Assert.StartsWith($"【測試】{name} ", (string)message["title"]!);
        Assert.Contains("模擬", (string)message["message"]!);
        Assert.DoesNotContain("機密", message.ToJsonString());
        Assert.Matches("^test-[0-9a-f]{32}$", app.Ntfy.Keys.Single());
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM Deliveries"));
        var entry = (await admin.Get("/audit?limit=1"))["items"]![0]!;
        Assert.Equal($"SendTestSummary 摘要排程 OK {name}範例；通知設定版本 1", $"{entry["action"]} {entry["target"]} {entry["result"]} {entry["detail"]}");
        await admin.Send(HttpMethod.Post, "/summaries/test-message", Test(1, kind == "Daily" ? "Weekly" : "Daily", "same"), HttpStatusCode.Conflict); // 同一識別碼不可換報別
        Assert.Single(app.Ntfy.Received);
    }

    [Fact]
    public async Task 通知停用_未設定_版本過期與無效報別都不試送_結果未知不重試()
    {
        using var app = TestApp.ForAdmin();
        var admin = await AdminSession.SignedIn(app);
        async Task Rejects(string code, object body, HttpStatusCode status = HttpStatusCode.Conflict) =>
            Assert.Equal(code, (string?)(await admin.Send(HttpMethod.Post, "/summaries/test-message", body, status))["code"]);
        await Rejects("NOTIFY_DISABLED", Test(0));
        await app.Configure(false, "http://ntfy", "todo", FakeNtfy.Token);
        await Rejects("NOTIFY_DISABLED", Test(1));
        await app.Configure(enabled: true);
        await Rejects("VERSION_CONFLICT", Test(1));
        await Rejects("VALIDATION_FAILED", Test(2, "Reminder"), HttpStatusCode.BadRequest);
        Assert.Empty(app.Ntfy.Requests);
        // 後台每分鐘限五次，因此改由服務核對結果未知
        app.Ntfy.LoseResponse = true;
        Assert.Equal(NotificationTestOutcome.Unknown, (await app.Notify(n => n.SendSummaryTestAsync(new("u1", 2, DeliveryKind.Evening), default))).Outcome);
        Assert.Equal(NotificationTestOutcome.Unknown, (await app.Notify(n => n.SendSummaryTestAsync(new("u1", 2, DeliveryKind.Evening), default))).Outcome);
        Assert.Single(app.Ntfy.Received);
        Assert.Equal("NOTIFY_UNKNOWN", app.Sql<string>("SELECT Result FROM AuditEntries ORDER BY Id DESC LIMIT 1"));
    }

    [Fact]
    public async Task 投遞紀錄可查晚間回顧_略過的空報標明原因()
    {
        var (app, admin) = await Start();
        using var _ = app;
        await app.Schedule(evening: new() { Enabled = true, Days = [DayOfWeek.Tuesday], Time = new(9, 0), SkipEmpty = true });
        await app.Dispatch();
        Assert.Equal("Evening Stopped", (await app.Get("/api/deliveries"))[0] is { } sent ? $"{sent["kind"]} {sent["status"]}" : "");
        var item = (await admin.Get("/deliveries?kind=Evening"))["items"]!.AsArray().Single()!;
        Assert.Equal(("Empty", 0, "Stopped"), ((string?)item["skipReason"], (int)item["attempts"]!, (string?)item["status"]));
        Assert.Equal("[]", (await admin.Get("/deliveries/stats"))["outages"]!.ToJsonString());
    }

    [Fact]
    public async Task 沒有後台的部署升級後沿用舊開關_當天已送出的不重送()
    {
        using var app = TestApp.WithReminders(("NextCueX:Summary:Daily", "true"), ("NextCueX:Summary:Weekly", "true"));
        app.Clock.Now = DateTimeOffset.Parse("2026-12-27T08:00:00+08:00");
        await app.Dispatch();
        app.Release();
        using (var db = Database.Context(app.DatabasePath))
            db.GetService<IMigrator>().Migrate("20270101141506_DeliveryAttempts");
        app.RestartMigrated();
        Assert.Single(Directory.GetFiles(app.Paths.Backups, "*-pre-upgrade.db"));
        app.Clock.Now = DateTimeOffset.Parse("2026-12-27T08:10:00+08:00");
        await app.Dispatch();
        app.Clock.Now = DateTimeOffset.Parse("2026-12-27T20:00:00+08:00");
        await app.Dispatch();
        Assert.Equal(["daily-2026-12-27", "weekly-2026-12-27"], app.Ntfy.Keys);
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM SummarySettings"));
    }

    [Fact]
    public async Task 隔離還原後保留摘要排程_解除後沿用()
    {
        using var app = TestApp.WithReminders();
        await app.Schedule(evening: new() { Enabled = true, Days = [DayOfWeek.Wednesday], Time = new(21, 0), SkipEmpty = true });
        var before = Stored(app);
        app.Admin(["backup"]);
        var name = Path.GetFileName(Directory.GetFiles(app.Paths.Backups, "*-manual.db").Single());
        await app.Schedule(evening: new() { Enabled = false, Days = [], Time = new(22, 0), SkipEmpty = false });
        app.Release();
        var (code, output) = app.Admin(["restore", name, "--replace"]);
        Assert.True(code == 0, output);
        Assert.DoesNotContain("沒有摘要排程", output);
        var settings = app.Settings;
        app.Settings = [.. settings, ("NextCueX:NotificationIsolation", "true"), ("NextCueX:Summary:Daily", "true")];
        app.Restart();
        Assert.Equal(before, Stored(app));
        app.Settings = settings;
        app.Restart();
        Assert.Equal("2026-12-23T13:00:00", (await app.NextSummaries()).Items[2].NextAtUtc?.ToString("s"));
    }
}
