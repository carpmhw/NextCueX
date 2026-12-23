using System.Net;

namespace NextCueX.Tests;

public class QueryTests
{
    /// <summary>只取編號，讓篩選與排序的斷言保持簡短。</summary>
    static async Task<int[]> Ids(TestApp app, string query) =>
        [.. (await app.Get("/api/tasks" + query))["items"]!.AsArray().Select(i => (int)i!["id"]!)];

    [Fact(DisplayName = "A13 回顧日到達時列於待回顧，不列逾期")]
    public async Task A13()
    {
        using var app = new TestApp();
        var id = await app.Add("備份", new { status = "Todo", reviewDate = "2026-12-23" });
        var someday = await app.Add("研究", new { status = "Someday", reviewDate = "2026-12-23" });
        Assert.Empty(await app.Summary());
        app.Clock.Now = app.Clock.Now.AddDays(1);
        Assert.Equal([$"review:{id},{someday}"], await app.Summary());
        app.Clock.Now = app.Clock.Now.AddDays(7);
        Assert.Equal([$"review:{id},{someday}"], await app.Summary());
        Assert.False((bool)(await app.Task(id))["isOverdue"]!);
    }

    [Fact(DisplayName = "A14 進行中且無期限在摘要恰好出現一次")]
    public async Task A14()
    {
        using var app = new TestApp();
        var id = await app.Add("比較方案", new { status = "InProgress", reviewDate = "2026-12-22" });
        Assert.Equal([$"inProgress:{id}"], await app.Summary());
        Assert.Equal([$"inProgress:{id}"], await app.Summary("?range=week"));
    }

    [Fact(DisplayName = "A15 搜尋「憑證」命中標題、備註與專案")]
    public async Task A15()
    {
        using var app = new TestApp();
        var title = await app.Add("更新 NAS 憑證");
        var notes = await app.Add("週末工作", new { notes = "順便換憑證" });
        var project = await app.Add("盤點", new { project = "憑證管理" });
        await app.Add("繳費");
        Assert.Equal([title, notes, project], await Ids(app, "?q=" + Uri.EscapeDataString("憑證")));
    }

    [Theory]
    [InlineData("%", "折扣 50% 截止")]
    [InlineData("_", "檢查 my_table")]
    [InlineData("\\", @"清理 C:\temp")]
    public async Task 萬用字元只做字面比對(string keyword, string title)
    {
        using var app = new TestApp();
        await app.Add("一般事項");
        var id = await app.Add(title);
        Assert.Equal([id], await Ids(app, "?q=" + Uri.EscapeDataString(keyword)));
    }

    [Fact]
    public async Task 依專案_狀態_期限區間篩選並分頁()
    {
        using var app = new TestApp();
        var a = await app.Add("甲", new { project = "NAS", status = "Todo", dueDate = "2026-12-23" });
        var b = await app.Add("乙", new { project = "NAS", dueAt = "2026-12-24T23:30:00+08:00" });
        var c = await app.Add("丙", new { project = "家用", status = "Todo", dueAt = "2026-12-25T00:00:00+08:00" });
        Assert.Equal([a, b], await Ids(app, "?project=NAS"));
        Assert.Equal([a, c], await Ids(app, "?status=Todo"));
        Assert.Equal([a, b, c], await Ids(app, "?status=Todo&status=Inbox"));
        Assert.Equal([b], await Ids(app, "?dueFrom=2026-12-24&dueTo=2026-12-24"));
        Assert.Equal([c], await Ids(app, "?dueFrom=2026-12-25"));
        var page = await app.Get("/api/tasks?page=2&pageSize=2");
        Assert.Equal(3, (int)page["total"]!);
        Assert.Equal([c], page["items"]!.AsArray().Select(i => (int)i!["id"]!));
    }

    [Theory]
    [InlineData("/api/tasks?status=Unknown")]
    [InlineData("/api/tasks?status=99")]
    [InlineData("/api/tasks?q=%00")] // SQLite 會在此截斷樣式而命中全部
    [InlineData("/api/tasks?page=0")]
    [InlineData("/api/tasks?page=2147483647")] // 位移量會溢位
    [InlineData("/api/tasks?page=abc")]
    [InlineData("/api/tasks?pageSize=101")]
    [InlineData("/api/tasks?dueFrom=2026-13-01")]
    [InlineData("/api/tasks?dueFrom=2026-12-25&dueTo=2026-12-24")]
    [InlineData("/api/summary?range=month")]
    [InlineData("/api/summary?date=9999-12-31")]
    [InlineData("/api/summary?date=xx")]
    public async Task 無效查詢條件回_400(string url)
    {
        using var app = new TestApp();
        Assert.Equal("VALIDATION_FAILED", (string?)(await app.Get(url, HttpStatusCode.BadRequest))["code"]);
    }

    [Fact]
    public async Task 不存在的待辦回_404()
    {
        using var app = new TestApp();
        Assert.Equal("TASK_NOT_FOUND", (string?)(await app.Get("/api/tasks/99", HttpStatusCode.NotFound))["code"]);
        await app.Get("/api/tasks/99/events", HttpStatusCode.NotFound);
        await app.Patch(99, 1, new { notes = "x" }, expect: HttpStatusCode.NotFound);
        await app.SetStatus(99, 1, "Done", HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task 條件重疊時依順序只歸入第一組()
    {
        using var app = new TestApp();
        var waiting = await app.Add("等廠商", new { status = "Waiting", dueDate = "2026-12-21" });
        var overdue = await app.Add("逾期", new { status = "InProgress", dueDate = "2026-12-21", reviewDate = "2026-12-22" });
        var today = await app.Add("今天", new { status = "InProgress", dueDate = "2026-12-22" });
        var doing = await app.Add("進行中", new { status = "InProgress" });
        var review = await app.Add("回顧", new { reviewDate = "2026-12-22" });
        var none = await app.Add("無期限");
        await app.Add("下週才到期", new { status = "Todo", dueDate = "2026-12-28", reviewDate = "2026-12-22" });
        await app.Add("下週才等", new { status = "Waiting", dueDate = "2026-12-28" });
        await app.Add("有空再說", new { status = "Someday" });
        await app.Add("未來回顧", new { reviewDate = "2026-12-28" });
        foreach (var status in new[] { "Done", "Cancelled" })
            await app.SetStatus(await app.Add(status, new { dueDate = "2026-12-22" }), 1, status);

        string[] expected = [$"waiting:{waiting}", $"overdue:{overdue}", $"dueInPeriod:{today}", $"inProgress:{doing}", $"review:{review}", $"noDue:{none}"];
        Assert.Equal(expected, await app.Summary());
        Assert.Equal(expected, await app.Summary("?range=week"));
        var group = (await app.Get("/api/summary"))["groups"]![0]!;
        Assert.True((bool)group["items"]![0]!["isOverdue"]!);
        Assert.Equal(12, (int)(await app.Get("/api/tasks"))["total"]!);
    }

    [Fact]
    public async Task 本週算到週日_下週一起屬於下一週()
    {
        using var app = new TestApp();
        var sunday = await app.Add("週日", new { dueAt = "2026-12-27T23:59:59+08:00" });
        var monday = await app.Add("週一", new { dueDate = "2026-12-28" });
        var week = await app.Get("/api/summary?range=week");
        Assert.Equal("2026-12-22", (string?)week["from"]);
        Assert.Equal("2026-12-27", (string?)week["to"]);
        Assert.Equal([$"dueInPeriod:{sunday}"], await app.Summary("?range=week"));
        Assert.Equal([$"dueInPeriod:{sunday}"], await app.Summary("?date=2026-12-27&range=week"));
        Assert.Equal([$"overdue:{sunday}", $"dueInPeriod:{monday}"], await app.Summary("?date=2026-12-28&range=week"));
    }

    [Fact]
    public async Task 組內依優先級_期限_編號排序()
    {
        using var app = new TestApp();
        var low = await app.Add("低", new { priority = "Low", dueDate = "2026-12-22" });
        var late = await app.Add("一般晚", new { dueDate = "2026-12-24" });
        var early1 = await app.Add("一般早一", new { dueDate = "2026-12-23" });
        var early2 = await app.Add("一般早二", new { dueDate = "2026-12-23" });
        var high = await app.Add("高", new { priority = "High", dueDate = "2026-12-25" });
        Assert.Equal([$"dueInPeriod:{high},{early1},{early2},{late},{low}"], await app.Summary("?range=week"));
    }

    [Fact]
    public async Task 查詢未來日期時_期間之前到期的事項列為逾期()
    {
        using var app = new TestApp();
        var id = await app.Add("明天到期", new { dueDate = "2026-12-23" });
        Assert.Equal([$"overdue:{id}"], await app.Summary("?date=2026-12-24"));
        Assert.False((bool)(await app.Task(id))["isOverdue"]!);
    }
}
