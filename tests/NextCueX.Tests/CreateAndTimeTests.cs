using System.Net;

namespace NextCueX.Tests;

public class CreateAndTimeTests
{
    [Fact(DisplayName = "A01 僅日期的期限不補時刻，並標示星期")]
    public async Task A01()
    {
        using var app = new TestApp();
        var result = await app.Create("更新 NAS 憑證", new { dueDate = "2026-12-26" });
        var task = result["task"]!;
        Assert.Equal("2026-12-26", (string?)task["dueDate"]);
        Assert.Equal("週六", (string?)task["dueWeekday"]);
        Assert.Null(task["dueAt"]);
        Assert.Null(task["dueAtUtc"]);
        Assert.Equal("2026-12-22", (string?)result["serverToday"]);
        Assert.Equal("週二", (string?)result["serverTodayWeekday"]);
    }

    [Fact(DisplayName = "A02 精確時間存為 UTC，顯示台北時間")]
    public async Task A02()
    {
        using var app = new TestApp();
        var task = (await app.Create("交報表", new { dueAt = "2026-12-23T09:00:00+08:00" }))["task"]!;
        Assert.Equal("2026-12-23T01:00:00Z", app.Sql<string>("SELECT DueAtUtc FROM Tasks"));
        Assert.Equal("2026-12-23T01:00:00Z", (string?)task["dueAtUtc"]);
        Assert.Equal("2026-12-23T09:00:00+08:00", (string?)task["dueAt"]);
        Assert.Equal("週三", (string?)task["dueWeekday"]);
        Assert.Null(task["dueDate"]);
    }

    [Fact(DisplayName = "A07 日期型期限當晚 23:59 未逾期，隔日 00:00 逾期")]
    public async Task A07()
    {
        using var app = new TestApp();
        var id = await app.Add("繳費", new { dueDate = "2026-12-22" });
        app.Clock.Now = DateTimeOffset.Parse("2026-12-22T23:59:59+08:00");
        Assert.False((bool)(await app.Task(id))["isOverdue"]!);
        app.Clock.Now = DateTimeOffset.Parse("2026-12-23T00:00:00+08:00");
        Assert.True((bool)(await app.Task(id))["isOverdue"]!);
    }

    [Fact(DisplayName = "A08 精確期限當下未逾期，一秒後逾期")]
    public async Task A08()
    {
        using var app = new TestApp();
        var id = await app.Add("交報表", new { dueAt = "2026-12-23T09:00:00+08:00" });
        app.Clock.Now = DateTimeOffset.Parse("2026-12-23T09:00:00+08:00");
        Assert.False((bool)(await app.Task(id))["isOverdue"]!);
        app.Clock.Now = DateTimeOffset.Parse("2026-12-23T09:00:01+08:00");
        Assert.True((bool)(await app.Task(id))["isOverdue"]!);
    }

    [Fact]
    public async Task 不同時差的期限依實際先後排序()
    {
        using var app = new TestApp();
        var third = await app.Add("台北 12:00", new { dueAt = "2026-12-23T12:00:00+08:00" });
        var first = await app.Add("東京 11:00", new { dueAt = "2026-12-23T11:00:00+09:00" });
        var second = await app.Add("倫敦 03:00", new { dueAt = "2026-12-23T03:00:00Z" });
        var none = await app.Add("無期限");
        var day = await app.Add("當日", new { dueDate = "2026-12-23" });
        var ids = (await app.Get("/api/tasks"))["items"]!.AsArray().Select(i => (int)i!["id"]!);
        Assert.Equal([first, second, third, day, none], ids);
    }

    [Fact]
    public async Task 僅需標題與請求識別碼_其餘套用預設值()
    {
        using var app = new TestApp();
        var task = (await app.Create("  買電池  "))["task"]!;
        Assert.Equal("買電池", (string?)task["title"]);
        Assert.Equal("Inbox", (string?)task["status"]);
        Assert.Equal("Normal", (string?)task["priority"]);
        Assert.Equal("Asia/Taipei", (string?)task["timeZone"]);
        Assert.Equal(1, (int)task["version"]!);
        Assert.Equal("2026-12-22T01:00:00Z", (string?)task["createdAtUtc"]);
    }

    [Fact]
    public async Task 標題長度界線為去空白後_1_至_200_字()
    {
        using var app = new TestApp();
        await app.Create("   ", expect: HttpStatusCode.BadRequest);
        await app.Create(new string('字', 201), expect: HttpStatusCode.BadRequest);
        await app.Create(new string('字', 200));
        await app.Create(string.Concat(Enumerable.Repeat("🔋", 200)));
        Assert.Equal(2, app.Sql<int>("SELECT COUNT(*) FROM Tasks"));
    }

    [Theory]
    [InlineData("""{"dueAt":"2026-12-23T09:00:00"}""")]                              // 缺時差
    [InlineData("""{"dueAt":"2026-12-23"}""")]
    [InlineData("""{"dueAt":"2026-12-23T25:00:00+08:00"}""")]
    [InlineData("""{"dueDate":"2026-02-30"}""")]
    [InlineData("""{"dueDate":"9999-12-31"}""")]                                      // 換算隔日零時會溢位
    [InlineData("""{"dueDate":"2026-12-26","dueAt":"2026-12-26T09:00:00+08:00"}""")]  // 兩型並存
    [InlineData("""{"priority":"Urgent"}""")]
    [InlineData("""{"priority":1}""")]
    [InlineData("""{"priority":"Normal,High"}""")]                                   // 列舉不可用逗號組合
    [InlineData("""{"status":"Todo,InProgress"}""")]
    [InlineData("""{"status":"Done"}""")]
    [InlineData("""{"timeZone":"Mars/Olympus"}""")]
    [InlineData("""{"dateHintRecordedOn":"2026-12-22"}""")]                           // 沒有原話
    [InlineData("""{"dateHint":"下個月","remindHintRecordedOn":"2026-12-22"}""")]     // 對應的原話不存在
    [InlineData("""{"due":"2026-12-26"}""")]                                          // 拼錯欄位不可默默遺失
    public async Task 無效欄位回_400_且不寫入(string fields)
    {
        using var app = new TestApp();
        var error = await app.Create("測試", System.Text.Json.Nodes.JsonNode.Parse(fields), HttpStatusCode.BadRequest);
        Assert.Equal("VALIDATION_FAILED", (string?)error["code"]);
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM Tasks"));
    }

    [Fact]
    public async Task 保留提示原話並記錄當地說話日()
    {
        using var app = new TestApp();
        app.Clock.Now = DateTimeOffset.Parse("2026-12-23T00:30:00+08:00"); // UTC 仍是 12-22
        var task = (await app.Create("確認 Linode 費用", new { dateHint = "下個月", reviewDate = "2027-01-01" }))["task"]!;
        Assert.Equal("下個月", (string?)task["dateHint"]);
        Assert.Equal("2026-12-23", (string?)task["dateHintRecordedOn"]);
        Assert.Null(task["remindHintRecordedOn"]);
        Assert.Equal("週五", (string?)task["reviewWeekday"]);
        Assert.Null(task["dueDate"]);
    }
}
