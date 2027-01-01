using System.Net;
using System.Text.Json.Nodes;
using NextCueX.Core;
using NextCueX.Infrastructure;

namespace NextCueX.Tests;

/// <summary>後台的投遞統計與紀錄，經由管理 API 讀取。起始時刻為台北 2026-12-22（週二）09:00。</summary>
public class DeliveryDiagnosticsTests
{
    /// <summary>啟用後台與通知管道，可附加其他設定。</summary>
    static async Task<(TestApp App, AdminSession Admin)> Start(params (string Key, string Value)[] settings)
    {
        var app = TestApp.ForAdmin();
        app.Settings = [.. app.Settings, .. settings];
        await app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        app.Restart();
        return (app, await AdminSession.SignedIn(app));
    }

    static Task<JsonNode> Remind(TestApp app, int taskId, string at) =>
        app.Send(HttpMethod.Post, "/api/reminders", new { requestId = TestApp.NewId(), taskId, remindAt = at }, HttpStatusCode.Created);

    /// <summary>將時鐘設到指定時刻並執行一輪排程。</summary>
    static Task At(TestApp app, string time)
    {
        app.Clock.Now = DateTimeOffset.Parse(time);
        return app.Dispatch();
    }

    /// <summary>讀取管理 API。推進時鐘後登入會因閒置而失效，因此視需要重新登入。</summary>
    static async Task<JsonNode> Read(AdminSession admin, string path, HttpStatusCode expect = HttpStatusCode.OK)
    {
        if (!(bool)(await admin.Get("/session"))["signedIn"]!)
            await admin.Login();
        return await admin.Get(path, expect);
    }

    /// <summary>直接寫入一筆投遞，代表大量或升級前的紀錄。</summary>
    static void Insert(TestApp app, string key, string scheduledAtUtc, string kind = "Daily", string status = "Sent", int attempts = 1) =>
        app.Execute($"INSERT INTO Deliveries (Key, Kind, ScheduledAtUtc, Status, Attempts, LastAttemptAtUtc) VALUES ('{key}', '{kind}', '{scheduledAtUtc}', '{status}', {attempts}, '{scheduledAtUtc}')");

    /// <summary>各類型與狀態的筆數，格式為「類型:狀態=筆數」。</summary>
    static string Counts(JsonNode stats) => string.Join(',', stats["counts"]!.AsArray().Select(c => $"{c!["kind"]}:{c["status"]}={c["count"]}"));

    static string? Text(JsonNode node, string name) => (string?)node[name];

    [Fact]
    public async Task 沒有任何投遞時各時間為空_預設為近七日()
    {
        using var app = TestApp.ForAdmin();
        var stats = await (await AdminSession.SignedIn(app)).Get("/deliveries/stats");
        Assert.Equal("""{"asOfUtc":"2026-12-22T01:00:00Z","enabled":false,"isolated":false,"from":"2026-12-16","to":"2026-12-22","total":0,"counts":[],"pendingReminders":0,"failing":0,"outages":[]}""",
            stats.ToJsonString());
    }

    [Fact]
    public async Task 第三次未成功時標示連續失敗_第四次成功後解除並保留經過()
    {
        var (app, admin) = await Start();
        using var _ = app;
        await Remind(app, await app.Add("機密標題"), "2026-12-22T10:00:00+08:00");
        app.Ntfy.Down = true;
        await At(app, "2026-12-22T10:00:00+08:00");
        (app.Ntfy.Down, app.Ntfy.LoseResponse) = (false, true);
        await At(app, "2026-12-22T10:01:00+08:00");
        Assert.Equal(0, (int)(await Read(admin, "/deliveries/stats"))["failing"]!);
        (app.Ntfy.LoseResponse, app.Ntfy.Status) = (false, HttpStatusCode.Forbidden);
        await At(app, "2026-12-22T10:03:00+08:00");

        var stats = await Read(admin, "/deliveries/stats");
        Assert.Equal((1, 1, "Reminder:Unknown=1"), ((int)stats["failing"]!, (int)stats["pendingReminders"]!, Counts(stats))); // 結果未知但仍會重試，也算待送
        Assert.Equal("""[{"firstAtUtc":"2026-12-22T02:00:00Z","lastAtUtc":"2026-12-22T02:03:00Z","notSent":2,"unknown":1,"startKnown":true}]""", stats["outages"]!.ToJsonString());
        Assert.Equal(("2026-12-22T02:03:00Z", "2026-12-22T02:01:00Z", null), (Text(stats, "lastFailedAtUtc"), Text(stats, "lastUnknownAtUtc"), Text(stats, "lastAcceptedAtUtc")));
        Assert.Equal("""{"id":1,"kind":"Reminder","scheduledAtUtc":"2026-12-22T02:00:00Z","status":"Unknown","attempts":3,"retries":2,"unsettled":0,"lastAttemptAtUtc":"2026-12-22T02:03:00Z","nextAttemptAtUtc":"2026-12-22T02:07:00Z","lastFailure":"Rejected","failing":true,"historyComplete":true}""",
            (await Read(admin, "/deliveries"))["items"]!.AsArray().Single()!.ToJsonString());

        app.Ntfy.Status = HttpStatusCode.OK;
        await At(app, "2026-12-22T10:07:00+08:00");
        stats = await Read(admin, "/deliveries/stats");
        Assert.Equal((0, 0, "Reminder:Sent=1", "2026-12-22T02:07:00Z"), ((int)stats["failing"]!, (int)stats["pendingReminders"]!, Counts(stats), Text(stats, "lastAcceptedAtUtc")));
        Assert.Equal("2026-12-22T02:07:00Z", Text(stats["outages"]![0]!, "recoveredAtUtc"));
        Assert.Equal("2026-12-22T02:03:00Z", Text(stats, "lastFailedAtUtc")); // 恢復後仍可查
        var item = (await Read(admin, "/deliveries"))["items"]![0]!;
        Assert.Equal((4, 3, false, null), ((int)item["attempts"]!, (int)item["retries"]!, (bool)item["failing"]!, Text(item, "nextAttemptAtUtc")));
        var attempts = await Read(admin, "/deliveries/1/attempts");
        Assert.Equal(["1 NotSent Connection", "2 Unknown Connection", "3 NotSent Rejected", "4 Sent "],
            attempts["items"]!.AsArray().Select(a => $"{a!["number"]} {a["outcome"]} {a["failure"]}"));
        Assert.DoesNotContain("機密", item.ToJsonString() + attempts.ToJsonString() + stats.ToJsonString());
    }

    [Fact]
    public async Task 早報重試成功只算一筆_尚未到期的提醒計入待送()
    {
        var (app, admin) = await Start(("NextCueX:Summary:Daily", "true"), ("NextCueX:Summary:Weekly", "true"));
        using var _ = app;
        await Remind(app, await app.Add("備份"), "2026-12-28T10:00:00+08:00");
        app.Ntfy.Down = true;
        await At(app, "2026-12-27T08:00:00+08:00");
        app.Ntfy.Down = false;
        await At(app, "2026-12-27T08:01:00+08:00");
        var stats = await Read(admin, "/deliveries/stats?kind=Daily");
        Assert.Equal(("Daily:Sent=1", 1, 1, "2026-12-27T00:00:00Z"), (Counts(stats), (int)stats["total"]!, (int)stats["pendingReminders"]!, Text(stats, "lastFailedAtUtc")));
        await At(app, "2026-12-27T20:00:00+08:00");
        Assert.Equal("Daily:Sent=1,Weekly:Sent=1", Counts(await Read(admin, "/deliveries/stats")));
    }

    [Fact]
    public async Task 漏送通知與原提醒分別計入_待送的提醒不重複也不含漏送通知()
    {
        var (app, admin) = await Start();
        using var _ = app;
        var id = await app.Add("備份");
        await Remind(app, id, "2026-12-22T10:00:00+08:00");
        await Remind(app, id, "2026-12-25T10:00:00+08:00");
        app.Ntfy.LoseResponse = true;
        await At(app, "2026-12-22T10:00:00+08:00");
        // 結果未知的提醒改期後，舊的投遞仍可能待重試，只能算一筆
        await app.Send(HttpMethod.Patch, "/api/reminders/1", new { requestId = "p1", expectedVersion = 1, remindAt = "2026-12-22T11:00:00+08:00" });
        Assert.Equal(2, (int)(await Read(admin, "/deliveries/stats"))["pendingReminders"]!);
        (app.Ntfy.LoseResponse, app.Ntfy.Down) = (false, true);
        await At(app, "2026-12-24T12:00:00+08:00");
        var stats = await Read(admin, "/deliveries/stats");
        Assert.Equal((1, "Missed:Pending=1,Reminder:Unknown=1"), ((int)stats["pendingReminders"]!, Counts(stats)));
    }

    [Fact]
    public async Task 依服務當地日期_類型_狀態與最近失敗篩選_統計與明細一致()
    {
        var (app, admin) = await Start();
        using var _ = app;
        Insert(app, "a", "2026-12-15T15:59:59Z"); // 台北 12/15 23:59:59
        Insert(app, "b", "2026-12-15T16:00:00Z"); // 台北 12/16 00:00
        Insert(app, "c", "2026-12-17T16:00:00Z", "Weekly");
        await Remind(app, await app.Add("備份"), "2026-12-22T10:00:00+08:00");
        app.Ntfy.Status = HttpStatusCode.TooManyRequests;
        await At(app, "2026-12-22T10:00:00+08:00");
        app.Ntfy.Status = HttpStatusCode.OK;
        await At(app, "2026-12-22T10:01:00+08:00");
        foreach (var (query, expected) in new[]
        {
            ("", "4,3,2"), ("?all=true", "4,3,2,1"), ("?to=2026-12-15", "1"), ("?from=2026-12-16&to=2026-12-16", "2"), ("?from=2026-12-18", "4,3"),
            ("?all=true&kind=Daily", "2,1"), ("?all=true&status=Sent&kind=Weekly", "3"), ("?all=true&status=Unknown", ""),
            ("?failure=RateLimited", "4"), ("?all=true&failure=Rejected", ""),
        })
        {
            var page = await Read(admin, "/deliveries" + query);
            Assert.Equal((query, expected), (query, string.Join(',', page["items"]!.AsArray().Select(i => (int)i!["id"]!))));
            var stats = await Read(admin, "/deliveries/stats" + query);
            Assert.Equal((int)page["total"]!, (int)stats["total"]!);
            Assert.Equal((int)page["total"]!, stats["counts"]!.AsArray().Sum(c => (int)c!["count"]!));
        }
        foreach (var query in new[] { "?kind=daily", "?status=Failed", "?failure=403", "?from=12/22", "?page=0", "?all=true&from=2026-12-22" })
            Assert.Equal("VALIDATION_FAILED", Text(await Read(admin, "/deliveries" + query, HttpStatusCode.BadRequest), "code"));
    }

    [Fact]
    public async Task 超過一頁時統計涵蓋全部_依排定時間由新到舊()
    {
        var (app, admin) = await Start();
        using var _ = app;
        for (var i = 0; i < 60; i++)
            Insert(app, $"d{i}", $"2026-12-20T00:{i / 2:00}:00Z"); // 每兩筆同一時間，再依編號
        Assert.Equal(60, (int)(await Read(admin, "/deliveries/stats"))["total"]!);
        var ids = new List<int>();
        foreach (var page in new[] { 1, 2, 3 })
            ids.AddRange((await Read(admin, $"/deliveries?page={page}"))["items"]!.AsArray().Select(i => (int)i!["id"]!));
        Assert.Equal(Enumerable.Range(1, 60).Reverse(), ids);
    }

    [Fact]
    public async Task 升級前的紀錄標示歷程不全_不把最後嘗試當成接受時間_也不推估中斷起點()
    {
        var (app, admin) = await Start();
        using var _ = app;
        Insert(app, "old", "2026-12-21T00:00:00Z", attempts: 2);
        var stats = await Read(admin, "/deliveries/stats");
        Assert.Equal((null, null, 0), (Text(stats, "lastAcceptedAtUtc"), Text(stats, "trackedSinceUtc"), stats["outages"]!.AsArray().Count));
        var item = (await Read(admin, "/deliveries"))["items"]![0]!;
        Assert.Equal((false, null), ((bool)item["historyComplete"]!, Text(item, "lastFailure")));
        Assert.Empty((await Read(admin, "/deliveries/1/attempts"))["items"]!.AsArray());

        await Remind(app, await app.Add("備份"), "2026-12-22T10:00:00+08:00");
        app.Ntfy.Down = true;
        await At(app, "2026-12-22T10:00:00+08:00");
        stats = await Read(admin, "/deliveries/stats");
        Assert.Equal((false, "2026-12-22T02:00:00Z"), ((bool)stats["outages"]![0]!["startKnown"]!, Text(stats, "trackedSinceUtc")));
        // 觀測到接受之後的中斷，起點就是確定的
        app.Ntfy.Down = false;
        await At(app, "2026-12-22T10:01:00+08:00");
        await Remind(app, await app.Add("還書"), "2026-12-22T11:00:00+08:00");
        app.Ntfy.Down = true;
        await At(app, "2026-12-22T11:00:00+08:00");
        Assert.Equal([true, false], (await Read(admin, "/deliveries/stats"))["outages"]!.AsArray().Select(o => (bool)o!["startKnown"]!));
    }

    [Fact]
    public async Task 中斷跨越多筆投遞_依結算順序合併_只列最近十次()
    {
        var (app, admin) = await Start();
        using var _ = app;
        for (var i = 0; i < 12; i++)
        {
            var id = await app.Add($"事項 {i}");
            var start = DateTimeOffset.Parse("2026-12-22T10:00:00+08:00").AddHours(i);
            await Remind(app, id, $"{start:yyyy-MM-ddTHH:mm:sszzz}");
            await Remind(app, id, $"{start:yyyy-MM-ddTHH:mm:sszzz}");
            app.Ntfy.Down = true;
            await At(app, $"{start:O}");
            app.Ntfy.Down = false;
            await At(app, $"{start.AddMinutes(1):O}");
        }
        var outages = (await Read(admin, "/deliveries/stats"))["outages"]!.AsArray();
        Assert.Equal(10, outages.Count);
        Assert.All(outages, o => Assert.Equal((2, 0), ((int)o!["notSent"]!, (int)o["unknown"]!)));
        Assert.Equal(("2026-12-22T13:00:00Z", "2026-12-22T13:01:00Z"), (Text(outages[0]!, "firstAtUtc"), Text(outages[0]!, "recoveredAtUtc")));
    }

    [Fact]
    public async Task 停用或隔離時保留紀錄並標明_查閱不寫入也不連線()
    {
        var (app, admin) = await Start();
        using var _ = app;
        await Remind(app, await app.Add("備份"), "2026-12-22T10:00:00+08:00");
        app.Ntfy.Down = true;
        await At(app, "2026-12-22T10:00:00+08:00");
        await app.Configure(enabled: false);
        var requests = app.Ntfy.Requests.Count;
        string Dump() => string.Join('|', new[] { "Deliveries", "DeliveryAttempts", "Reminders", "AuditEntries", "NotificationSettings" }
            .Select(table => app.Sql<string>($"SELECT group_concat(Line) FROM (SELECT json_array({app.Sql<string>($"SELECT group_concat(name) FROM pragma_table_info('{table}')")}) AS Line FROM {table})")));
        await Read(admin, "/session");
        var before = Dump();
        var stats = await Read(admin, "/deliveries/stats");
        Assert.Equal((false, false, 1), ((bool)stats["enabled"]!, (bool)stats["isolated"]!, (int)stats["total"]!));
        await Read(admin, "/deliveries");
        await Read(admin, "/deliveries/1/attempts");
        Assert.Equal((before, requests), (Dump(), app.Ntfy.Requests.Count));

        app.Settings = [.. app.Settings, ("NextCueX:NotificationIsolation", "true")];
        app.Restart();
        stats = await (await AdminSession.SignedIn(app)).Get("/deliveries/stats");
        Assert.Equal((true, 1), ((bool)stats["isolated"]!, (int)stats["total"]!));
    }

    [Fact]
    public async Task 未登入_Client_憑證與其他入口都無法查詢()
    {
        var (app, admin) = await Start();
        using var _ = app;
        await Read(admin, "/deliveries");
        var client = app.Browser();
        client.DefaultRequestHeaders.Authorization = new("Bearer", TestApp.ChatGpt.Token);
        foreach (var path in new[] { "/admin/api/deliveries", "/admin/api/deliveries/stats", "/admin/api/deliveries/1/attempts" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await app.Browser().GetAsync(path)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await app.Http.GetAsync(path)).StatusCode);
        }
    }

    [Fact]
    public async Task 送出途中中斷的嘗試只列在歷程_不算中斷也不算最近一次未知()
    {
        var (app, admin) = await Start();
        using var _ = app;
        await Remind(app, await app.Add("備份"), "2026-12-22T10:00:00+08:00");
        app.Ntfy.During = () => throw new InvalidOperationException("模擬程式終止");
        await Assert.ThrowsAsync<InvalidOperationException>(() => At(app, "2026-12-22T10:00:00+08:00"));
        var stats = await Read(admin, "/deliveries/stats");
        Assert.Equal((0, null, 1, "2026-12-22T02:00:00Z"),
            (stats["outages"]!.AsArray().Count, Text(stats, "lastUnknownAtUtc"), (int)stats["pendingReminders"]!, Text(stats, "trackedSinceUtc")));
        Assert.Equal("""[{"number":1,"startedAtUtc":"2026-12-22T02:00:00Z","outcome":"Unknown"}]""", (await Read(admin, "/deliveries/1/attempts"))["items"]!.ToJsonString());
    }

    [Fact]
    public async Task 同一秒內先失敗後成功_視為已恢復()
    {
        var (app, admin) = await Start();
        using var _ = app;
        var id = await app.Add("備份");
        await Remind(app, id, "2026-12-22T10:00:00+08:00");
        await Remind(app, id, "2026-12-22T10:00:00+08:00");
        app.Ntfy.During = () =>
        {
            app.Ntfy.Status = app.Ntfy.Received.Count == 1 ? HttpStatusCode.InternalServerError : HttpStatusCode.OK;
            return Task.CompletedTask;
        };
        await At(app, "2026-12-22T10:00:00+08:00");
        var outage = (await Read(admin, "/deliveries/stats"))["outages"]!.AsArray().Single()!;
        Assert.Equal(("2026-12-22T02:00:00Z", "2026-12-22T02:00:00Z"), (Text(outage, "firstAtUtc"), Text(outage, "recoveredAtUtc")));
    }

    [Fact]
    public async Task 只有舊版本的投遞待重試時_提醒不算待送()
    {
        var (app, admin) = await Start();
        using var _ = app;
        await Remind(app, await app.Add("備份"), "2026-12-22T10:00:00+08:00");
        app.Ntfy.LoseResponse = true;
        await At(app, "2026-12-22T10:00:00+08:00");
        Assert.Equal(1, (int)(await Read(admin, "/deliveries/stats"))["pendingReminders"]!);
        app.Execute("UPDATE Reminders SET Version=2");
        Assert.Equal(0, (int)(await Read(admin, "/deliveries/stats"))["pendingReminders"]!);
    }

    /// <summary>統計、明細與狀態端點的告警，三者須一致。</summary>
    static async Task<(int Stats, bool Item, bool Status)> Failing(TestApp app, AdminSession admin) =>
        ((int)(await Read(admin, "/deliveries/stats?all=true"))["failing"]!,
            (await Read(admin, "/deliveries?all=true"))["items"]!.AsArray().Any(i => (bool)i!["failing"]!),
            (await app.Get("/api/status"))["warnings"]!.ToJsonString().Contains("NOTIFICATION_FAILING"));

    static readonly (int, bool, bool) Quiet = (0, false, false);
    static readonly (int, bool, bool) Alarm = (1, true, true);

    [Fact]
    public async Task 第三次尚未返回時不告警_之後成功也不告警()
    {
        var (app, admin) = await Start();
        using var _ = app;
        await Remind(app, await app.Add("備份"), "2026-12-22T10:00:00+08:00");
        app.Ntfy.Down = true;
        await At(app, "2026-12-22T10:00:00+08:00");
        await At(app, "2026-12-22T10:01:00+08:00");
        app.Ntfy.Down = false;
        ((int, bool, bool) Failing, string Item) seen = default;
        app.Ntfy.During = async () =>
        {
            var failing = await Failing(app, admin);
            var item = (await Read(admin, "/deliveries"))["items"]![0]!;
            seen = (failing, $"{item["attempts"]} {item["unsettled"]} {item["status"]}");
        };
        await At(app, "2026-12-22T10:03:00+08:00");
        Assert.Equal((Quiet, "3 1 Unknown"), seen);
        Assert.Equal(Quiet, await Failing(app, admin));
        Assert.Equal((3, 0), ((int)(await Read(admin, "/deliveries"))["items"]![0]!["attempts"]!, (int)(await Read(admin, "/deliveries"))["items"]![0]!["unsettled"]!));
    }

    [Fact]
    public async Task 第三次結果未知後告警_第四次進行中仍告警_成功後解除且歷程完整()
    {
        var (app, admin) = await Start();
        using var _ = app;
        await Remind(app, await app.Add("備份"), "2026-12-22T10:00:00+08:00");
        app.Ntfy.Down = true;
        await At(app, "2026-12-22T10:00:00+08:00");
        await At(app, "2026-12-22T10:01:00+08:00");
        (app.Ntfy.Down, app.Ntfy.LoseResponse) = (false, true);
        await At(app, "2026-12-22T10:03:00+08:00");
        Assert.Equal(Alarm, await Failing(app, admin));
        app.Ntfy.LoseResponse = false;
        (int, bool, bool) seen = default;
        app.Ntfy.During = async () => seen = await Failing(app, admin);
        await At(app, "2026-12-22T10:07:00+08:00");
        Assert.Equal(Alarm, seen);
        Assert.Equal(Quiet, await Failing(app, admin));
        Assert.Equal(["NotSent", "NotSent", "Unknown", "Sent"], (await Read(admin, "/deliveries/1/attempts"))["items"]!.AsArray().Select(a => (string)a!["outcome"]!));
    }

    [Fact]
    public async Task 摘要過了補送時間後不再告警_也不顯示下次時間_查閱不寫入()
    {
        var (app, admin) = await Start();
        using var _ = app;
        await app.Schedule(evening: new() { Enabled = true, Days = Enum.GetValues<DayOfWeek>(), Time = new(23, 0), SkipEmpty = false });
        app.Ntfy.Down = true;
        foreach (var time in new[] { "02:50", "02:51", "02:53" })
            await At(app, $"2026-12-23T{time}:00+08:00");
        Assert.Equal(Alarm, await Failing(app, admin));
        app.Clock.Now = DateTimeOffset.Parse("2026-12-23T03:00:00+08:00");
        const string row = "SELECT Status || Attempts || NextAttemptAtUtc FROM Deliveries";
        var before = app.Sql<string>(row);
        Assert.Equal(Quiet, await Failing(app, admin));
        Assert.Null((await Read(admin, "/deliveries"))["items"]![0]!["nextAttemptAtUtc"]);
        Assert.Equal(before, app.Sql<string>(row));
        await app.Dispatch();
        Assert.Equal("Stopped 3", app.Sql<string>("SELECT Status || ' ' || Attempts FROM Deliveries WHERE NextAttemptAtUtc IS NULL"));
        Assert.Equal(Quiet, await Failing(app, admin));
    }

    [Fact]
    public async Task 歷程不足以證明三次未成功時不告警_補足三次後才告警()
    {
        var (app, admin) = await Start();
        using var _ = app;
        await Remind(app, await app.Add("備份"), "2026-12-22T10:00:00+08:00");
        app.Ntfy.Down = true;
        await At(app, "2026-12-22T10:00:00+08:00");
        app.Execute("UPDATE Deliveries SET Attempts=3"); // 前兩次早於開始記錄歷程的版本
        app.Execute("UPDATE DeliveryAttempts SET Number=3");
        Assert.Equal(Quiet, await Failing(app, admin));
        Assert.False((bool)(await Read(admin, "/deliveries"))["items"]![0]!["historyComplete"]!);
        await At(app, "2026-12-22T10:10:00+08:00");
        Assert.Equal(Quiet, await Failing(app, admin));
        await At(app, "2026-12-22T10:30:00+08:00");
        Assert.Equal(Alarm, await Failing(app, admin));
        await app.Configure(enabled: false); // 診斷保留現況，狀態端點不告警
        Assert.Equal((1, true, false), await Failing(app, admin));
    }

    [Fact]
    public async Task 送出途中中斷的嘗試不計入告警次數()
    {
        var (app, admin) = await Start();
        using var _ = app;
        await Remind(app, await app.Add("備份"), "2026-12-22T10:00:00+08:00");
        app.Ntfy.During = () => throw new InvalidOperationException("模擬程式終止");
        await Assert.ThrowsAsync<InvalidOperationException>(() => At(app, "2026-12-22T10:00:00+08:00"));
        (app.Ntfy.During, app.Ntfy.Down) = (null, true);
        await At(app, "2026-12-22T10:01:00+08:00");
        await At(app, "2026-12-22T10:03:00+08:00");
        Assert.Equal(Quiet, await Failing(app, admin));
        var item = (await Read(admin, "/deliveries"))["items"]![0]!;
        Assert.Equal((3, 1), ((int)item["attempts"]!, (int)item["unsettled"]!));
        await At(app, "2026-12-22T10:07:00+08:00");
        Assert.Equal(Alarm, await Failing(app, admin));
    }
}
