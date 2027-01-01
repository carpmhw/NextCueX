using System.Net;
using NextCueX.Core;

namespace NextCueX.Tests;

/// <summary>早報、週報與晚間回顧的排程、期別去重、內容與下一時段查詢。</summary>
public class SummaryScheduleTests
{
    static readonly DayOfWeek[] Everyday = Enum.GetValues<DayOfWeek>();

    static SummaryPlan Plan(string time, string? weekend = null, bool enabled = true, bool skipEmpty = false, params DayOfWeek[] days) => new()
    {
        Enabled = enabled, Days = days.Length > 0 ? days : Everyday, Time = TimeOnly.Parse(time), WeekendTime = weekend is null ? null : TimeOnly.Parse(weekend), SkipEmpty = skipEmpty,
    };

    static SummaryPlan Weekly(DayOfWeek day, string time, bool skipEmpty = false) => Plan(time, skipEmpty: skipEmpty, days: day);

    /// <summary>將時鐘設到台北時刻並執行一輪排程。</summary>
    static Task At(TestApp app, string time)
    {
        app.Clock.Now = DateTimeOffset.Parse(time + "+08:00");
        return app.Dispatch();
    }

    /// <summary>指定報別的下一時段，格式為「台北時間」，已到期加上「待排定」，本期已處理加上「已處理」，沒有時為「無」。</summary>
    static async Task<string> Next(TestApp app, DeliveryKind kind)
    {
        var item = (await app.NextSummaries()).Items.Single(i => i.Kind == kind);
        return item.NextAtUtc is not { } at ? "無"
            : $"{at.AddHours(8):MM-dd HH:mm}{(item.Due ? " 待排定" : "")}{(item.PeriodHandled ? " 已處理" : "")}";
    }

    static string Deliveries(TestApp app) =>
        app.Sql<string>("SELECT group_concat(Key || ' ' || Status || ' ' || Attempts || ' ' || ifnull(SkipReason, '-'), ',') FROM (SELECT * FROM Deliveries ORDER BY Id)");

    [Fact]
    public async Task 早報只在勾選的星期送出_平日與週末各用自己的時間()
    {
        using var app = TestApp.WithReminders();
        await app.Schedule(Plan("08:00", "10:00", days: [DayOfWeek.Friday, DayOfWeek.Saturday]));
        foreach (var time in new[] { "2026-12-24T08:00:00", "2026-12-25T07:59:59", "2026-12-25T08:00:00", "2026-12-26T08:00:00", "2026-12-26T09:59:59" })
            await At(app, time);
        Assert.Equal(["daily-2026-12-25"], app.Ntfy.Keys);
        await At(app, "2026-12-26T10:00:00");
        await At(app, "2026-12-27T08:00:00");
        await At(app, "2026-12-27T10:00:00");
        Assert.Equal(["daily-2026-12-25", "daily-2026-12-26"], app.Ntfy.Keys);
        Assert.Equal("01-01 08:00", await Next(app, DeliveryKind.Daily));
    }

    [Theory]
    [InlineData(DayOfWeek.Monday, "2026-12-21")]
    [InlineData(DayOfWeek.Friday, "2026-12-25")]
    [InlineData(DayOfWeek.Sunday, "2026-12-27")]
    public async Task 週報不論排在哪天_都涵蓋下一個週一至週日(DayOfWeek day, string date)
    {
        using var app = TestApp.WithReminders();
        app.Clock.Now = DateTimeOffset.Parse("2026-12-20T09:00:00+08:00");
        await app.Add("本週日", new { dueDate = "2026-12-27" });
        await app.Add("下週日", new { dueDate = "2027-01-03" });
        await app.Add("下下週一", new { dueDate = "2027-01-04" });
        await app.Schedule(weekly: Weekly(day, "20:00"));
        await At(app, $"{date}T20:00:00");
        Assert.StartsWith("週報 12/28–1/3|", app.Ntfy.Messages.Single());
        Assert.Contains("・下週日", app.Ntfy.Messages.Single());
        Assert.DoesNotContain("下下週一", app.Ntfy.Messages.Single());
        Assert.Equal([$"weekly-{date}"], app.Ntfy.Keys);
    }

    [Fact]
    public async Task 同一週改變星期或時間不重送週報_預告跳到下一週()
    {
        using var app = TestApp.WithReminders();
        await app.Schedule(weekly: Weekly(DayOfWeek.Wednesday, "20:00"));
        await At(app, "2026-12-23T20:00:00");
        Assert.Equal("12-30 20:00", await Next(app, DeliveryKind.Weekly));
        await app.Schedule(weekly: Weekly(DayOfWeek.Friday, "18:00"));
        Assert.Equal("01-01 18:00 已處理", await Next(app, DeliveryKind.Weekly));
        await At(app, "2026-12-25T18:00:00");
        Assert.Single(app.Ntfy.Received);
        await app.Schedule(weekly: Weekly(DayOfWeek.Monday, "09:00"));
        Assert.Equal("12-28 09:00", await Next(app, DeliveryKind.Weekly));
        await At(app, "2026-12-28T09:00:00");
        Assert.Equal(["weekly-2026-12-23", "weekly-2026-12-28"], app.Ntfy.Keys);
    }

    [Fact]
    public async Task 同一天改變早報時間不重送_已建立的投遞沿用原時段()
    {
        using var app = TestApp.WithReminders();
        await app.Schedule(Plan("08:00"));
        app.Ntfy.LoseResponse = true;
        await At(app, "2026-12-23T08:00:00");
        await app.Schedule(Plan("20:00"));
        Assert.Equal("12-24 20:00 已處理", await Next(app, DeliveryKind.Daily));
        app.Ntfy.LoseResponse = false;
        await At(app, "2026-12-23T08:01:00"); // 同鍵重試
        await At(app, "2026-12-23T20:00:00");
        Assert.Equal(["daily-2026-12-23", "daily-2026-12-23"], app.Ntfy.Keys);
        Assert.Equal("2026-12-23T00:00:00Z", app.Sql<string>("SELECT ScheduledAtUtc FROM Deliveries"));
    }

    [Fact]
    public async Task 跨過午夜才恢復時_沿用原日期與原鍵_滿四小時停止並保留未知()
    {
        using var app = TestApp.WithReminders();
        await app.Add("當天到期", new { dueDate = "2026-12-22" });
        await app.Schedule(evening: Plan("23:00"));
        app.Clock.Now = DateTimeOffset.Parse("2026-12-23T01:00:00+08:00");
        Assert.Equal("12-22 23:00 待排定", await Next(app, DeliveryKind.Evening));
        app.Ntfy.LoseResponse = true;
        await app.Dispatch();
        Assert.Equal("12-23 23:00", await Next(app, DeliveryKind.Evening));
        app.Restart();
        await At(app, "2026-12-23T02:59:59");
        Assert.Equal(["evening-2026-12-22", "evening-2026-12-22"], app.Ntfy.Keys);
        Assert.Equal("晚間回顧 12/22 週二|【當日到期未完成】1 筆\n・當天到期", app.Ntfy.Messages.Distinct().Single());
        await At(app, "2026-12-23T03:00:00");
        await At(app, "2026-12-23T04:00:00");
        Assert.Equal(2, app.Ntfy.Received.Count);
        Assert.Equal("evening-2026-12-22 Unknown 2 -", Deliveries(app));
        Assert.Equal(1, app.Sql<int>("SELECT NextAttemptAtUtc IS NULL FROM Deliveries"));
    }

    [Fact]
    public async Task 早報跨過午夜才送出時_當日到期的事項不算逾期()
    {
        using var app = TestApp.WithReminders();
        await app.Add("前一天到期", new { dueDate = "2026-12-21" });
        await app.Add("當天到期", new { dueDate = "2026-12-22" });
        await app.Schedule(Plan("23:00"));
        await At(app, "2026-12-23T01:00:00");
        Assert.Equal(["早報 12/22 週二|【逾期】1 筆\n・前一天到期\n【期間內到期】1 筆\n・當天到期"], app.Ntfy.Messages);
        Assert.Equal(["overdue:1,2"], await app.Summary("?date=2026-12-22")); // 查詢過去日期仍以現在判斷
    }

    [Fact]
    public async Task 週一送出後改到週日_預告為十三天後()
    {
        using var app = TestApp.WithReminders();
        await app.Schedule(weekly: Weekly(DayOfWeek.Monday, "08:00"));
        await At(app, "2026-12-28T08:00:00");
        await app.Schedule(weekly: Weekly(DayOfWeek.Sunday, "20:00"));
        Assert.Equal("01-10 20:00 已處理", await Next(app, DeliveryKind.Weekly));
    }

    [Theory]
    [InlineData("2026-12-23T02:59:59", "12-22 23:00 待排定")]
    [InlineData("2026-12-23T03:00:00", "12-23 23:00")]
    public async Task 時段未滿四小時才算可排定(string now, string expected)
    {
        using var app = TestApp.WithReminders();
        await app.Schedule(evening: Plan("23:00"));
        app.Clock.Now = DateTimeOffset.Parse(now + "+08:00");
        Assert.Equal(expected, await Next(app, DeliveryKind.Evening));
    }

    [Fact]
    public async Task 晚間回顧列出當日完成_逾期與當日未完成_每筆只列一次()
    {
        using var app = TestApp.WithReminders();
        var yesterday = await app.Add("昨天完成");
        await app.SetStatus(yesterday, 1, "Done");
        app.Clock.Now = DateTimeOffset.Parse("2026-12-23T09:00:00+08:00");
        await app.SetStatus(await app.Add("今天完成但原已逾期", new { dueDate = "2026-12-22" }), 1, "Done");
        await app.SetStatus(await app.Add("今天取消", new { dueDate = "2026-12-23" }), 1, "Cancelled");
        await app.Add("早就逾期", new { dueDate = "2026-12-21" });
        await app.Add("下午已過時", new { dueAt = "2026-12-23T15:00:00+08:00" });
        await app.SetStatus(await app.Add("今天到期等待中", new { dueDate = "2026-12-23", notes = "機密備註" }), 1, "Waiting");
        await app.Add("深夜到期", new { dueAt = "2026-12-23T23:30:00+08:00" });
        await app.Add("明天到期", new { dueDate = "2026-12-24" });
        await app.Add("沒有期限");
        await app.Schedule(evening: Plan("20:00"));
        await At(app, "2026-12-23T20:00:00");
        Assert.Equal(["晚間回顧 12/23 週三|【當日完成】1 筆\n・今天完成但原已逾期\n【逾期】2 筆\n・早就逾期\n・下午已過時\n【當日到期未完成】2 筆\n・深夜到期\n・今天到期等待中"], app.Ntfy.Messages);
    }

    [Fact]
    public async Task 空報預設照送_三種報別各有日期與提示()
    {
        using var app = TestApp.WithReminders();
        await app.Schedule(Plan("08:00"), Weekly(DayOfWeek.Wednesday, "08:00"), Plan("08:00"));
        await At(app, "2026-12-23T08:00:00");
        Assert.Equal(["早報 12/23 週三|目前沒有待處理的事項", "週報 12/28–1/3|目前沒有待處理的事項", "晚間回顧 12/23 週三|當日沒有完成、逾期或到期的事項"], app.Ntfy.Messages);
    }

    [Fact]
    public async Task 略過空報時本期結束且不外送_之後新增也不補發()
    {
        using var app = TestApp.WithReminders();
        await app.Schedule(Plan("08:00", skipEmpty: true));
        await At(app, "2026-12-23T08:00:00");
        Assert.Equal("daily-2026-12-23 Stopped 0 Empty", Deliveries(app));
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM DeliveryAttempts"));
        Assert.Equal("12-24 08:00", await Next(app, DeliveryKind.Daily));
        await app.Add("稍後新增");
        await app.Schedule(Plan("09:00"));
        await At(app, "2026-12-23T09:00:00");
        Assert.Empty(app.Ntfy.Requests);
        await At(app, "2026-12-24T09:00:00");
        Assert.Equal(["daily-2026-12-24"], app.Ntfy.Keys);
        Assert.DoesNotContain("NOTIFICATION_FAILING", (await app.Get("/api/status"))["warnings"]!.ToJsonString());
    }

    [Fact]
    public async Task 結果未知後內容已空_停止重試但不改稱沒有送出()
    {
        using var app = TestApp.WithReminders();
        var id = await app.Add("唯一的事");
        await app.Schedule(Plan("08:00", skipEmpty: true));
        app.Ntfy.LoseResponse = true;
        await At(app, "2026-12-23T08:00:00");
        await app.SetStatus(id, 1, "Done");
        await At(app, "2026-12-23T08:01:00");
        Assert.Single(app.Ntfy.Received);
        Assert.Equal("daily-2026-12-23 Unknown 1 Empty", Deliveries(app));
    }

    [Fact]
    public async Task 關閉單一報別即停止待重試_未知結果保留_其他通知不受影響()
    {
        using var app = TestApp.WithReminders();
        await app.Schedule(Plan("08:00"), evening: Plan("08:00"));
        app.Ntfy.During = () =>
        {
            app.Ntfy.Status = app.Ntfy.Received.Count == 1 ? HttpStatusCode.GatewayTimeout : HttpStatusCode.InternalServerError;
            return Task.CompletedTask;
        };
        await app.Send(HttpMethod.Post, "/api/reminders", new { requestId = "r1", taskId = await app.Add("備份"), remindAt = "2026-12-23T08:00:30+08:00" }, HttpStatusCode.Created);
        await At(app, "2026-12-23T08:00:00");
        Assert.Equal("daily-2026-12-23 Unknown 1 -,evening-2026-12-23 Pending 1 -", Deliveries(app));
        await app.Schedule(Plan("08:00", enabled: false), evening: Plan("08:00", enabled: false));
        Assert.Equal("daily-2026-12-23 Unknown 1 -,evening-2026-12-23 Stopped 1 -", Deliveries(app));
        (app.Ntfy.During, app.Ntfy.Status) = (null, HttpStatusCode.OK);
        await At(app, "2026-12-23T08:01:00");
        Assert.Equal("reminder-1-v1", app.Ntfy.Keys.Last());
        Assert.Equal(3, app.Ntfy.Received.Count);
        Assert.Equal("無", await Next(app, DeliveryKind.Daily));
        await app.Schedule(Plan("08:00")); // 重新開啟也不重建已處理的期別
        await At(app, "2026-12-23T08:05:00");
        Assert.Equal(3, app.Ntfy.Received.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "Sent")]
    [InlineData(HttpStatusCode.InternalServerError, "Stopped")]
    [InlineData(HttpStatusCode.GatewayTimeout, "Unknown")]
    public async Task 送出途中關閉報別_依實際結果結算且不再重試(HttpStatusCode status, string expected)
    {
        using var app = TestApp.WithReminders();
        await app.Schedule(Plan("08:00"));
        app.Ntfy.Status = status;
        app.Ntfy.During = () => app.Schedule(Plan("08:00", enabled: false));
        await At(app, "2026-12-23T08:00:00");
        app.Ntfy.During = null;
        await At(app, "2026-12-23T08:30:00");
        Assert.Single(app.Ntfy.Received);
        Assert.Equal($"daily-2026-12-23 {expected} 1 -", Deliveries(app));
    }

    [Fact]
    public async Task 舊部署開關關閉後_待重試的早報不再送出()
    {
        using var app = TestApp.WithReminders(("NextCueX:Summary:Daily", "true"));
        app.Ntfy.Down = true;
        await At(app, "2026-12-23T08:00:00");
        app.Ntfy.Down = false;
        app.Settings = [.. app.Settings.Where(s => !s.Key.StartsWith("NextCueX:Summary"))];
        app.Restart();
        await At(app, "2026-12-23T08:01:00");
        Assert.Empty(app.Ntfy.Received);
        Assert.Equal("daily-2026-12-23 Stopped 1 -", Deliveries(app));
    }

    [Fact]
    public async Task 停用與隔離時下一時段為空且原因不同_偏好與待送保留()
    {
        using var app = TestApp.WithReminders();
        await app.Schedule(Plan("08:00"), Weekly(DayOfWeek.Sunday, "20:00"));
        app.Ntfy.Down = true;
        await At(app, "2026-12-23T08:00:00");
        app.Ntfy.Down = false;
        var before = app.Sql<string>("SELECT Status || Attempts || NextAttemptAtUtc FROM Deliveries");
        await app.Configure(enabled: false);
        app.Clock.Now = DateTimeOffset.Parse("2026-12-24T08:00:00+08:00");
        async Task<string> Describe()
        {
            await app.Dispatch();
            var next = await app.NextSummaries();
            return $"{next.Enabled} {next.Isolated} {string.Join(',', next.Items.Select(i => $"{i.Kind}:{i.Enabled}:{i.NextAtUtc}"))}";
        }
        Assert.Equal("False False Daily:True:,Weekly:True:,Evening:False:", await Describe());
        await app.Configure(enabled: true);
        app.Settings = [.. app.Settings, ("NextCueX:NotificationIsolation", "true")];
        app.Restart();
        Assert.Equal("True True Daily:True:,Weekly:True:,Evening:False:", await Describe());
        Assert.Empty(app.Ntfy.Requests);
        Assert.Equal(before, app.Sql<string>("SELECT Status || Attempts || NextAttemptAtUtc FROM Deliveries"));
    }

    [Fact]
    public async Task 查詢下一時段回報觀測時間與時區_不寫入也不外連()
    {
        using var app = TestApp.WithReminders();
        await app.Schedule(Plan("09:00"), Weekly(DayOfWeek.Sunday, "20:00"), Plan("20:00", "21:30"));
        var before = app.Sql<string>("SELECT (SELECT COUNT(*) FROM Deliveries) || (SELECT COUNT(*) FROM AuditEntries) || (SELECT COUNT(*) FROM AdminRequests)");
        var next = await app.NextSummaries();
        Assert.Equal((DateTime.Parse("2026-12-22T01:00:00Z").ToUniversalTime(), "Asia/Taipei", true, false), (next.AsOfUtc, next.TimeZone, next.Enabled, next.Isolated));
        Assert.Equal(["12-22 09:00 待排定", "12-27 20:00", "12-22 20:00"],
            [await Next(app, DeliveryKind.Daily), await Next(app, DeliveryKind.Weekly), await Next(app, DeliveryKind.Evening)]);
        Assert.Equal(before, app.Sql<string>("SELECT (SELECT COUNT(*) FROM Deliveries) || (SELECT COUNT(*) FROM AuditEntries) || (SELECT COUNT(*) FROM AdminRequests)"));
        Assert.Empty(app.Ntfy.Requests);
    }

    [Fact]
    public async Task 昨夜與今晨的時段同時到期時各送一次()
    {
        using var app = TestApp.WithReminders();
        await app.Schedule(Plan("23:30", "00:30")); // 週五 23:30，週六 00:30
        app.Clock.Now = DateTimeOffset.Parse("2026-12-26T01:00:00+08:00");
        Assert.Equal("12-25 23:30 待排定", await Next(app, DeliveryKind.Daily));
        await app.Dispatch();
        Assert.Equal(["daily-2026-12-25", "daily-2026-12-26"], app.Ntfy.Keys);
        Assert.Equal("12-27 00:30", await Next(app, DeliveryKind.Daily));
    }

    /// <summary>投遞的「狀態 嘗試次數 下次時間」，直接讀取資料庫，沒有下次時間為 -。</summary>
    static string Retry(TestApp app) => app.Sql<string>("SELECT Status || ' ' || Attempts || ' ' || ifnull(NextAttemptAtUtc, '-') FROM Deliveries");

    /// <summary>只開啟一種報別，排在週二 23:00，截止為週三 03:00（UTC 12/22 19:00）。</summary>
    static Task Late(TestApp app, DeliveryKind kind) => kind switch
    {
        DeliveryKind.Daily => app.Schedule(daily: Plan("23:00")),
        DeliveryKind.Weekly => app.Schedule(weekly: Weekly(DayOfWeek.Tuesday, "23:00")),
        _ => app.Schedule(evening: Plan("23:00")),
    };

    [Theory]
    [InlineData(DeliveryKind.Daily)]
    [InlineData(DeliveryKind.Weekly)]
    [InlineData(DeliveryKind.Evening)]
    public async Task 退避跨過截止時_結算後即沒有下次時間_之後不再送出(DeliveryKind kind)
    {
        using var app = TestApp.WithReminders();
        await Late(app, kind);
        app.Ntfy.LoseResponse = true;
        await At(app, "2026-12-23T01:00:00");
        Assert.Equal("Unknown 1 2026-12-22T17:01:00Z", Retry(app));
        await At(app, "2026-12-23T02:59:59");
        Assert.Equal("Unknown 2 -", Retry(app));
        app.Clock.Now = DateTimeOffset.Parse("2026-12-23T03:00:00+08:00");
        Assert.Null((await app.Get("/api/deliveries"))[0]!["nextAttemptAtUtc"]);
        await At(app, "2026-12-23T03:00:00");
        await At(app, "2026-12-23T03:01:59");
        var key = $"{kind.ToString().ToLowerInvariant()}-2026-12-22";
        Assert.Equal([key, key], app.Ntfy.Keys);
        Assert.Equal("Unknown 2 -", Retry(app));
        Assert.Equal(2, app.Sql<int>("SELECT COUNT(*) FROM DeliveryAttempts WHERE Outcome='Unknown' AND SettledAtUtc IS NOT NULL"));
    }

    [Theory]
    [InlineData("2026-12-23T02:58:59", "Pending 1 2026-12-22T18:59:59Z")]
    [InlineData("2026-12-23T02:59:00", "Stopped 1 -")] // 下次恰好落在截止時刻
    public async Task 退避恰好到達截止時不排重試_差一秒仍保留(string time, string expected)
    {
        using var app = TestApp.WithReminders();
        await Late(app, DeliveryKind.Evening);
        app.Ntfy.Down = true;
        await At(app, time);
        Assert.Equal(expected, Retry(app));
        app.Ntfy.Down = false;
        await At(app, "2026-12-23T02:59:59");
        Assert.Equal(expected.StartsWith("Pending") ? 1 : 0, app.Ntfy.Received.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "Sent 1 -", "Sent")]
    [InlineData(HttpStatusCode.InternalServerError, "Stopped 1 -", "NotSent")]
    [InlineData(HttpStatusCode.GatewayTimeout, "Unknown 1 -", "Unknown")]
    public async Task 截止前送出而截止後才有結果_照實記錄且不再重試(HttpStatusCode status, string expected, string outcome)
    {
        using var app = TestApp.WithReminders();
        await Late(app, DeliveryKind.Evening);
        app.Ntfy.Status = status;
        app.Ntfy.During = () =>
        {
            app.Clock.Now = DateTimeOffset.Parse("2026-12-23T03:00:05+08:00");
            return Task.CompletedTask;
        };
        await At(app, "2026-12-23T02:58:00");
        Assert.Equal(expected, Retry(app));
        Assert.Equal($"{outcome} 2026-12-22T19:00:05Z", app.Sql<string>("SELECT Outcome || ' ' || SettledAtUtc FROM DeliveryAttempts"));
        (app.Ntfy.During, app.Ntfy.Status) = (null, HttpStatusCode.OK);
        await At(app, "2026-12-23T03:01:00");
        Assert.Equal(["evening-2026-12-22"], app.Ntfy.Keys);
        Assert.Equal(expected, Retry(app));
    }

    [Theory]
    [InlineData("Pending", "2026-12-22T19:01:59Z", "2026-12-23T02:59:59", "Stopped 1 -")] // 尚未截止，但下次時間已越界
    [InlineData("Unknown", "2026-12-22T19:01:59Z", "2026-12-23T03:00:30", "Unknown 1 -")]
    [InlineData("Pending", "2026-12-22T18:59:30Z", "2026-12-23T03:00:30", "Stopped 1 -")]
    public async Task 舊版留下的越界重試_查閱不寫入_停用與隔離不消耗_啟用後首輪停止(string status, string next, string now, string expected)
    {
        using var app = TestApp.WithReminders();
        await Late(app, DeliveryKind.Evening);
        app.Ntfy.Down = true;
        await At(app, "2026-12-23T02:50:00");
        app.Ntfy.Down = false;
        app.Execute($"UPDATE Deliveries SET Status='{status}', NextAttemptAtUtc='{next}'");
        var before = $"{status} 1 {next}";
        app.Restart();
        app.Clock.Now = DateTimeOffset.Parse(now + "+08:00");
        Assert.Null((await app.Get("/api/deliveries"))[0]!["nextAttemptAtUtc"]);
        Assert.Equal(before, Retry(app));

        await app.Configure(enabled: false);
        await app.Dispatch();
        Assert.Equal(before, Retry(app));
        await app.Configure(enabled: true);
        var settings = app.Settings;
        app.Settings = [.. settings, ("NextCueX:NotificationIsolation", "true")];
        app.Restart();
        await app.Dispatch();
        Assert.Equal(before, Retry(app));
        app.Settings = settings;
        app.Restart();
        await app.Dispatch();
        Assert.Equal(expected, Retry(app));
        Assert.Empty(app.Ntfy.Received);
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM DeliveryAttempts"));
    }

    [Fact]
    public async Task 一般提醒與漏送通知不受四小時限制()
    {
        using var app = TestApp.WithReminders();
        var id = await app.Add("備份");
        foreach (var (request, at) in new[] { ("r1", "2026-12-23T08:00:00+08:00"), ("r2", "2026-12-22T10:00:00+08:00") })
            await app.Send(HttpMethod.Post, "/api/reminders", new { requestId = request, taskId = id, remindAt = at }, HttpStatusCode.Created);
        app.Ntfy.Down = true;
        await At(app, "2026-12-23T11:00:00"); // 一筆補送、一筆合併為漏送
        await At(app, "2026-12-23T15:30:00");
        Assert.Equal(2, app.Sql<int>("SELECT COUNT(*) FROM Deliveries WHERE Status='Pending' AND Attempts=2 AND NextAttemptAtUtc='2026-12-23T07:32:00Z'"));
        app.Ntfy.Down = false;
        await At(app, "2026-12-23T15:32:00");
        Assert.Equal(["missed-reminder-2-v1", "reminder-1-v1"], app.Ntfy.Keys.Order());
    }
}
