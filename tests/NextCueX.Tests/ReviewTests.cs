using System.Net;
using System.Text.Json.Nodes;

namespace NextCueX.Tests;

/// <summary>起始時刻為台北 2026-12-22（週二）09:00。</summary>
public class ReviewTests
{
    /// <summary>查詢一項規則，query 為其餘參數，須以 &amp; 開頭。</summary>
    static Task<JsonNode> Review(TestApp app, string rule, string query = "") => app.Get($"/api/review?rule={rule}{query}");

    /// <summary>只取編號，並核對總數與單頁筆數一致。</summary>
    static async Task<int[]> Ids(TestApp app, string rule, string query = "")
    {
        var page = await Review(app, rule, query);
        int[] ids = [.. page["items"]!.AsArray().Select(i => (int)i!["id"]!)];
        Assert.Equal(ids.Length, (int)page["total"]!);
        return ids;
    }

    static void SetClock(TestApp app, string time) => app.Clock.Now = DateTimeOffset.Parse(time);

    [Fact]
    public async Task 最後異動滿_14_天整才列為久未異動_已結束的不列()
    {
        using var app = new TestApp();
        var id = await app.Add("整理照片", new { status = "Someday" });
        foreach (var status in new[] { "Done", "Cancelled" })
            await app.SetStatus(await app.Add(status), 1, status);

        SetClock(app, "2027-01-05T08:59:59+08:00");
        Assert.Empty(await Ids(app, "Stale"));
        SetClock(app, "2027-01-05T09:00:00+08:00");
        var item = Assert.Single((await Review(app, "Stale"))["items"]!.AsArray())!;
        Assert.Equal((id, 14, "2026-12-22T09:00:00+08:00"), ((int)item["id"]!, (int)item["days"]!, (string?)item["lastChangedAt"]));
    }

    [Fact]
    public async Task 等待滿一週時_修改備註不重算_離開再進入才重算()
    {
        using var app = new TestApp();
        var created = await app.Add("等報價", new { status = "Waiting" });
        var id = await app.Add("等廠商");
        SetClock(app, "2026-12-23T09:00:00+08:00");
        await app.SetStatus(id, 1, "Waiting");
        SetClock(app, "2026-12-29T09:00:00+08:00");
        // 備註刻意寫成歷程的格式，不可誤認為狀態變更
        await app.Patch(id, 2, new { notes = """{"status":{"to":"Todo"}}""" });
        await app.SetStatus(id, 3, "Waiting"); // 狀態沒有改變，仍是同一段等待

        SetClock(app, "2026-12-30T08:59:59+08:00");
        Assert.Equal([created], await Ids(app, "Waiting"));
        SetClock(app, "2026-12-30T09:00:00+08:00");
        var page = await Review(app, "Waiting");
        Assert.Equal([created, id], page["items"]!.AsArray().Select(i => (int)i!["id"]!));
        Assert.Equal((7, "2026-12-23T09:00:00+08:00"), ((int)page["items"]![1]!["days"]!, (string?)page["items"]![1]!["waitingSince"]));
        Assert.Equal(0, (int)page["undetermined"]!);
        Assert.DoesNotContain(id, await Ids(app, "Stale"));

        await app.SetStatus(id, 4, "InProgress");
        await app.SetStatus(id, 5, "Waiting");
        Assert.Equal([created], await Ids(app, "Waiting"));
        SetClock(app, "2027-01-06T09:00:00+08:00");
        Assert.Equal([created, id], await Ids(app, "Waiting"));
    }

    [Fact]
    public async Task 歷程不足以判斷等待時間時排除並回報筆數()
    {
        using var app = new TestApp();
        var missing = await app.Add("沒有歷程", new { status = "Waiting", project = "甲" });
        var known = await app.Add("有歷程", new { status = "Waiting" });
        app.Execute($"DELETE FROM TaskEvents WHERE TaskId = {missing}");
        SetClock(app, "2027-01-05T09:00:00+08:00");
        var page = await Review(app, "Waiting");
        Assert.Equal([known], page["items"]!.AsArray().Select(i => (int)i!["id"]!));
        Assert.Equal((1, 1), ((int)page["total"]!, (int)page["undetermined"]!));
        Assert.Equal(0, (int)(await Review(app, "Waiting", "&project=乙"))["undetermined"]!);
    }

    [Fact]
    public async Task 匯入的事項由匯入時起算等待_可能更久時回報無法判斷_未來的完成時間不列()
    {
        using var app = new TestApp();
        var (code, output) = app.Admin(["import", "--commit"], """
            - [ ] 等很久 | id=T-1 | status=Waiting | created=2026-10-20
            - [ ] 剛開始等 | id=T-2 | status=Waiting | created=2026-12-20
            - [x] 完成時間有誤 | id=T-3 | status=Done | completed=2026-12-23T09:00+08:00 | created=2026-12-20
            """);
        Assert.True(code == 0, output);
        async Task<(int[] Ids, int Undetermined)> Waiting() => (await Ids(app, "Waiting"), (int)(await Review(app, "Waiting"))["undetermined"]!);

        var (ids, undetermined) = await Waiting();
        Assert.Empty(ids);
        Assert.Equal(1, undetermined); // 建立不到一週的事項不可能已等待滿一週，不算無法判斷
        Assert.Empty(await Ids(app, "CompletedThisWeek"));

        SetClock(app, "2026-12-29T08:59:59+08:00");
        (ids, undetermined) = await Waiting();
        Assert.Empty(ids);
        Assert.Equal(2, undetermined);
        SetClock(app, "2026-12-29T09:00:00+08:00");
        (ids, undetermined) = await Waiting();
        Assert.Equal([1, 2], ids);
        Assert.Equal(0, undetermined);
        Assert.Contains("匯入", (string?)(await Review(app, "Waiting"))["items"]![0]!["reason"]);
    }

    [Fact]
    public async Task 同一筆可由多項規則分別找到_且不補期限()
    {
        using var app = new TestApp();
        var id = await app.Add("確認費用", new { dateHint = "下個月", reviewDate = "2027-01-01", notes = "機密備註" });
        SetClock(app, "2027-01-05T09:00:00+08:00");
        foreach (var rule in new[] { "Stale", "Inbox", "Hints", "NoDue" })
        {
            var page = await Review(app, rule);
            Assert.Equal(id, (int)Assert.Single(page["items"]!.AsArray())!["id"]!);
            Assert.False(string.IsNullOrWhiteSpace((string?)page["items"]![0]!["reason"]));
            Assert.DoesNotContain("機密", page.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }
        var task = await app.Task(id);
        Assert.Null(task["dueDate"]);
        Assert.Equal(1, (int)task["version"]!);
    }

    [Fact]
    public async Task 收件匣_兩種原話與無期限各自判斷()
    {
        using var app = new TestApp();
        var both = await app.Add("兩種原話", new
        {
            status = "Todo", dateHint = "過陣子", dateHintRecordedOn = "2026-12-01", remindHint = "明早八點", remindHintRecordedOn = "2026-12-20",
        });
        var remind = await app.Add("只有提醒原話", new { remindHint = "週五提醒我", dueDate = "2026-12-30" });
        var exact = await app.Add("精確期限", new { dueAt = "2026-12-30T09:00:00+08:00" });
        var review = await app.Add("只有回顧日", new { status = "Todo", reviewDate = "2026-12-30" });
        await app.SetStatus(await app.Add("已完成", new { dateHint = "下個月" }), 1, "Done");

        Assert.Equal([remind, exact], await Ids(app, "Inbox"));
        Assert.Equal([both, review], await Ids(app, "NoDue"));
        Assert.Equal([both, remind], await Ids(app, "Hints"));
        var items = (await Review(app, "Hints"))["items"]!;
        Assert.Equal(["過陣子", "2026-12-01", "明早八點", "2026-12-20"],
            new[] { "dateHint", "dateHintRecordedOn", "remindHint", "remindHintRecordedOn" }.Select(f => (string?)items[0]![f]));
        Assert.Equal([null, null, "週五提醒我", "2026-12-22"],
            new[] { "dateHint", "dateHintRecordedOn", "remindHint", "remindHintRecordedOn" }.Select(f => (string?)items[1]![f]));
    }

    /// <summary>新增提醒，回傳編號。</summary>
    static async Task<int> Remind(TestApp app, int taskId, string at) =>
        (int)(await app.Send(HttpMethod.Post, "/api/reminders", new { requestId = TestApp.NewId(), taskId, remindAt = at }, HttpStatusCode.Created))["reminder"]!["id"]!;

    [Fact]
    public async Task 即將到期只含今天至後天且未逾期的事項()
    {
        using var app = new TestApp();
        var today = await app.Add("今天", new { dueDate = "2026-12-22" });
        var last = await app.Add("後天", new { dueDate = "2026-12-24" });
        var now = await app.Add("此刻", new { dueAt = "2026-12-22T09:00:00+08:00" });
        var end = await app.Add("後天最後一秒", new { dueAt = "2026-12-24T23:59:59+08:00" });
        await app.Add("昨天", new { dueDate = "2026-12-21" });
        await app.Add("剛逾期", new { dueAt = "2026-12-22T08:59:59+08:00" });
        await app.Add("大後天", new { dueDate = "2026-12-25" });
        await app.Add("大後天零時", new { dueAt = "2026-12-25T00:00:00+08:00" });
        await app.Add("外地的後天", new { dueAt = "2026-12-24T12:00:00-05:00", timeZone = "America/New_York" }); // 台北已是大後天
        await app.Add("無期限");
        await app.SetStatus(await app.Add("已完成", new { dueDate = "2026-12-22" }), 1, "Done");

        Assert.Equal([today, last, now, end], await Ids(app, "DueWithoutReminder"));
        var items = (await Review(app, "DueWithoutReminder"))["items"]!;
        Assert.Equal(("2026-12-22", null, "週二"), ((string?)items[0]!["dueDate"], (string?)items[0]!["dueAt"], (string?)items[0]!["dueWeekday"]));
        Assert.Equal((null, "2026-12-24T23:59:59+08:00", "週四"), ((string?)items[3]!["dueDate"], (string?)items[3]!["dueAt"], (string?)items[3]!["dueWeekday"]));
    }

    [Fact]
    public async Task 即將到期以服務的今天為下限_外地還沒過完的昨天不列()
    {
        using var app = TestApp.WithReminders();
        const string newYork = "America/New_York"; // 此刻是 12/21 20:00
        var yesterday = await app.Add("紐約昨天", new { dueDate = "2026-12-21", timeZone = newYork });
        var today = await app.Add("紐約今天", new { dueDate = "2026-12-22", timeZone = newYork });
        var last = await app.Add("紐約後天", new { dueDate = "2026-12-24", timeZone = newYork });
        await app.Add("紐約大後天", new { dueDate = "2026-12-25", timeZone = newYork });
        var soon = await app.Add("紐約昨晚九點", new { dueAt = "2026-12-21T21:00:00-05:00", timeZone = newYork }); // 台北今天 10:00
        Assert.False((bool)(await app.Task(yesterday))["isOverdue"]!);
        Assert.Equal([today, last, soon], await Ids(app, "DueWithoutReminder"));

        await Remind(app, soon, "2026-12-22T10:00:00+08:00"); // 期限當刻仍算
        await Remind(app, last, "2026-12-25T13:00:00+08:00"); // 紐約 12/25 零時，已不在期限內
        Assert.Equal([today, last], await Ids(app, "DueWithoutReminder"));
        await Remind(app, last, "2026-12-25T12:59:59+08:00");
        Assert.Equal([today], await Ids(app, "DueWithoutReminder"));
    }

    [Fact]
    public async Task 外地已過完的今天視為逾期_不列入即將到期()
    {
        using var app = new TestApp();
        var id = await app.Add("東京今天", new { dueDate = "2026-12-22", timeZone = "Asia/Tokyo" });
        SetClock(app, "2026-12-22T22:59:59+08:00");
        Assert.Equal([id], await Ids(app, "DueWithoutReminder"));
        SetClock(app, "2026-12-22T23:00:00+08:00"); // 東京的隔日零時
        Assert.Empty(await Ids(app, "DueWithoutReminder"));
    }

    [Fact]
    public async Task 只有現在至期限內等待送出的提醒才算有提醒()
    {
        using var app = TestApp.WithReminders();
        var hint = await app.Add("只有原話", new { dueDate = "2026-12-22", remindHint = "晚上提醒我" });
        var cancelled = await app.Add("已取消", new { dueDate = "2026-12-22" });
        await app.Send(HttpMethod.Patch, $"/api/reminders/{await Remind(app, cancelled, "2026-12-22T20:00:00+08:00")}",
            new { requestId = TestApp.NewId(), expectedVersion = 1, cancel = true });
        var midnight = await app.Add("明日零時", new { dueDate = "2026-12-22" });
        await Remind(app, midnight, "2026-12-23T00:00:00+08:00");
        var tonight = await app.Add("今晚", new { dueDate = "2026-12-22" });
        await Remind(app, tonight, "2026-12-22T23:59:59+08:00");
        var exact = await app.Add("準時", new { dueAt = "2026-12-22T18:00:00+08:00" });
        await Remind(app, exact, "2026-12-22T18:00:00+08:00");
        var late = await app.Add("晚一秒", new { dueAt = "2026-12-22T18:00:00+08:00" });
        await Remind(app, late, "2026-12-22T18:00:01+08:00");
        var sent = await app.Add("已送出", new { dueDate = "2026-12-22" });
        await Remind(app, sent, "2026-12-22T10:00:00+08:00");
        Assert.Equal([hint, cancelled, midnight, late], await Ids(app, "DueWithoutReminder"));

        SetClock(app, "2026-12-22T10:00:00+08:00");
        Assert.DoesNotContain(sent, await Ids(app, "DueWithoutReminder")); // 此刻的提醒仍算在內
        SetClock(app, "2026-12-22T10:00:01+08:00");
        Assert.Contains(sent, await Ids(app, "DueWithoutReminder")); // 時間已過，即使尚未送出也不算後續提醒
        await app.Dispatch();
        int[] expected = [hint, cancelled, midnight, late, sent];
        Assert.Equal(expected, await Ids(app, "DueWithoutReminder"));
        Assert.True((bool)(await Review(app, "DueWithoutReminder"))["notificationsEnabled"]!);

        await app.Configure(enabled: false);
        Assert.Equal(expected, await Ids(app, "DueWithoutReminder"));
        Assert.False((bool)(await Review(app, "DueWithoutReminder"))["notificationsEnabled"]!);
        Assert.Null((await Review(app, "NoDue"))["notificationsEnabled"]);
    }

    [Fact]
    public async Task 日期型期限的提醒界線採用該筆待辦的時區()
    {
        using var app = TestApp.WithReminders();
        var inside = await app.Add("界線前", new { dueDate = "2026-12-22", timeZone = "America/New_York" });
        await Remind(app, inside, "2026-12-23T12:59:59+08:00");
        var outside = await app.Add("界線上", new { dueDate = "2026-12-22", timeZone = "America/New_York" });
        await Remind(app, outside, "2026-12-23T13:00:00+08:00"); // 紐約的隔日零時
        Assert.Equal([outside], await Ids(app, "DueWithoutReminder"));
    }

    [Fact]
    public async Task 本週完成由週一零時起算_重開與取消的不列()
    {
        using var app = new TestApp();
        SetClock(app, "2026-12-20T23:59:59+08:00");
        await app.SetStatus(await app.Add("週日深夜"), 1, "Done");
        SetClock(app, "2026-12-21T00:00:00+08:00");
        var monday = await app.Add("週一零時");
        await app.SetStatus(monday, 1, "Done");
        var reopened = await app.Add("重開");
        await app.SetStatus(reopened, 1, "Done");
        await app.SetStatus(await app.Add("取消"), 1, "Cancelled");
        await app.Add("未完成");
        SetClock(app, "2026-12-22T09:00:00+08:00");
        await app.SetStatus(reopened, 2, "Todo");

        var item = Assert.Single((await Review(app, "CompletedThisWeek"))["items"]!.AsArray())!;
        Assert.Equal((monday, "Done", "2026-12-21T00:00:00+08:00"), ((int)item["id"]!, (string?)item["status"], (string?)item["completedAt"]));
        SetClock(app, "2026-12-27T23:59:59+08:00");
        Assert.Equal([monday], await Ids(app, "CompletedThisWeek"));
        SetClock(app, "2026-12-28T00:00:00+08:00");
        Assert.Empty(await Ids(app, "CompletedThisWeek"));
    }

    [Fact]
    public async Task 專案回顧區分未結案與本週完成_只比對全名()
    {
        using var app = new TestApp();
        SetClock(app, "2026-12-20T09:00:00+08:00");
        await app.SetStatus(await app.Add("上週完成", new { project = "搬家" }), 1, "Done");
        SetClock(app, "2026-12-22T09:00:00+08:00");
        var done = await app.Add("訂貨車", new { project = "搬家" });
        await app.SetStatus(done, 1, "Done");
        var open = await app.Add("打包", new { project = "搬家", status = "Waiting", dueDate = "2026-12-22" });
        await app.SetStatus(await app.Add("買紙箱", new { project = "搬家" }), 1, "Cancelled");
        await app.Add("備用鑰匙", new { project = "搬家備用" });
        await app.Add("沒有專案");

        var page = await Review(app, "Project", "&project=" + Uri.EscapeDataString(" 搬家 "));
        Assert.Equal(2, (int)page["total"]!);
        Assert.Equal([(done, "本週完成", "2026-12-22T09:00:00+08:00"), (open, "未結案", null)],
            page["items"]!.AsArray().Select(i => ((int)i!["id"]!, (string?)i["reason"], (string?)i["completedAt"])));
    }

    [Fact]
    public async Task 先套用規則與專案再計數及分頁()
    {
        using var app = new TestApp();
        var ids = new List<int>();
        for (var i = 0; i < 5; i++)
        {
            ids.Add(await app.Add($"無期限 {i}", new { project = "NAS", priority = i % 2 == 0 ? "Low" : "High" }));
            await app.Add($"有期限 {i}", new { project = "NAS", dueDate = "2026-12-30" });
            await app.Add($"別的專案 {i}", new { project = "NAS2" });
        }
        foreach (var (number, expected) in new[] { (1, ids[..2]), (2, ids[2..4]), (3, ids[4..]), (4, []) })
        {
            var page = await Review(app, "NoDue", $"&project=NAS&page={number}&pageSize=2");
            Assert.Equal(expected, page["items"]!.AsArray().Select(i => (int)i!["id"]!));
            Assert.Equal((5, number, 2, "NoDue", "2026-12-22", "週二"), ((int)page["total"]!, (int)page["page"]!, (int)page["pageSize"]!,
                (string?)page["rule"], (string?)page["serverToday"], (string?)page["serverTodayWeekday"]));
        }
        Assert.Equal(10, (await Ids(app, "NoDue", "&project=")).Length); // 與清單相同，空白視為不限專案
    }

    [Theory]
    [InlineData("")]
    [InlineData("?rule=Unknown")]
    [InlineData("?rule=0")]
    [InlineData("?rule=stale")]
    [InlineData("?rule=Project")]
    [InlineData("?rule=Project&project=%20")]
    [InlineData("?rule=Inbox&page=0")]
    [InlineData("?rule=Inbox&page=1000001")]
    [InlineData("?rule=Inbox&pageSize=0")]
    [InlineData("?rule=Inbox&pageSize=101")]
    [InlineData("?rule=Inbox&page=abc")]
    public async Task 無效的回顧條件回_400(string query)
    {
        using var app = new TestApp();
        Assert.Equal("VALIDATION_FAILED", (string?)(await app.Get("/api/review" + query, HttpStatusCode.BadRequest))["code"]);
    }
}
