using System.Net;
using System.Text.Json.Nodes;

namespace NextCueX.Tests;

public class PatchAndStatusTests
{
    [Fact(DisplayName = "A09 替 Someday 設期限回 SOMEDAY_DUE_CONFLICT，資料不變")]
    public async Task A09()
    {
        using var app = new TestApp();
        var id = await app.Add("研究 Grafana Alloy", new { status = "Someday" });
        var error = await app.Patch(id, 1, new { dueDate = "2026-12-26" }, expect: HttpStatusCode.Conflict);
        Assert.Equal("SOMEDAY_DUE_CONFLICT", (string?)error["code"]);
        var task = await app.Task(id);
        Assert.Null(task["dueDate"]);
        Assert.Equal(1, (int)task["version"]!);
    }

    [Fact]
    public async Task 新增或轉為有期限的_Someday_同樣拒絕()
    {
        using var app = new TestApp();
        var created = await app.Create("甲", new { status = "Someday", dueAt = "2026-12-26T09:00:00+08:00" }, HttpStatusCode.Conflict);
        Assert.Equal("SOMEDAY_DUE_CONFLICT", (string?)created["code"]);
        var id = await app.Add("乙", new { dueDate = "2026-12-26" });
        var moved = await app.SetStatus(id, 1, "Someday", HttpStatusCode.Conflict);
        Assert.Equal("SOMEDAY_DUE_CONFLICT", (string?)moved["code"]);
        Assert.Equal("Inbox", (string?)(await app.Task(id))["status"]);
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM Tasks"));
    }

    [Fact(DisplayName = "A10 clearFields 清除期限成功，傳入 null 回 400")]
    public async Task A10()
    {
        using var app = new TestApp();
        var id = await app.Add("繳費", new { dueDate = "2026-12-26" });
        await app.Patch(id, 1, new { dueDate = (string?)null }, expect: HttpStatusCode.BadRequest);
        Assert.Equal("2026-12-26", (string?)(await app.Task(id))["dueDate"]);
        var task = (await app.Patch(id, 1, null, ["due"]))["task"]!;
        Assert.Null(task["dueDate"]);
        Assert.Equal(2, (int)task["version"]!);
    }

    [Fact]
    public async Task 未提供的欄位維持不變()
    {
        using var app = new TestApp();
        var id = await app.Add("繳費", new { notes = "備註", project = "家用", priority = "High", dueDate = "2026-12-26", reviewDate = "2026-12-24", remindHint = "明早八點" });
        var task = (await app.Patch(id, 1, new { title = "繳電費" }))["task"]!;
        Assert.Equal(["繳電費", "備註", "家用", "High", "2026-12-26", "2026-12-24", "明早八點"],
            new[] { "title", "notes", "project", "priority", "dueDate", "reviewDate", "remindHint" }.Select(f => (string?)task[f]));
    }

    [Fact]
    public async Task 改設一型期限時自動清除另一型()
    {
        using var app = new TestApp();
        var id = await app.Add("繳費", new { dueDate = "2026-12-26" });
        var precise = (await app.Patch(id, 1, new { dueAt = "2026-12-27T09:00:00+08:00" }))["task"]!;
        Assert.Null(precise["dueDate"]);
        var day = (await app.Patch(id, 2, new { dueDate = "2026-12-28" }))["task"]!;
        Assert.Null(day["dueAtUtc"]);
        Assert.Equal("2026-12-28", (string?)day["dueDate"]);
    }

    [Fact]
    public async Task 所有可清除欄位都能清除()
    {
        using var app = new TestApp();
        var id = await app.Add("繳費", new { notes = "x", project = "y", dueAt = "2026-12-26T09:00:00+08:00", reviewDate = "2026-12-24", dateHint = "a", remindHint = "b" });
        var one = (await app.Patch(id, 1, null, ["dateHint"]))["task"]!;
        Assert.Null(one["dateHintRecordedOn"]);
        Assert.Equal("2026-12-22", (string?)one["remindHintRecordedOn"]);
        var task = (await app.Patch(id, 2, null, ["due", "reviewDate", "remindHint", "notes", "project"]))["task"]!;
        Assert.All(["notes", "project", "dueAt", "dueAtUtc", "reviewDate", "dateHint", "remindHint", "dateHintRecordedOn", "remindHintRecordedOn"], f => Assert.Null(task[f]));
    }

    [Theory]
    [InlineData("""{"status":"Done"}""", null)]                        // 狀態須走專用操作
    [InlineData("""{"dueDate":"2026-12-26"}""", "due")]                // 同欄位同時設定與清除
    [InlineData("""{"dueAt":"2026-12-26T09:00:00+08:00"}""", "due")]
    [InlineData("""{"notes":"x"}""", "notes")]
    [InlineData("""{"notes":"x"}""", "title")]                         // 不可清除
    [InlineData("""{"notes":"x"}""", "status")]
    [InlineData("""{"notes":null}""", null)]
    [InlineData("""{"notes":" "}""", null)]
    [InlineData("""{"title":" "}""", null)]
    [InlineData("""{"dueDate":"2026-12-26","dueAt":"2026-12-26T09:00:00+08:00"}""", null)]
    [InlineData("""{"unknown":1}""", null)]
    [InlineData("""{"priority":"Normal,High"}""", null)]
    [InlineData("""{}""", null)]                                       // 沒有任何變更
    [InlineData("""[]""", null)]
    public async Task 不合法的修改回_400_且資料不變(string patch, string? clear)
    {
        using var app = new TestApp();
        var id = await app.Add("繳費");
        var error = await app.Patch(id, 1, JsonNode.Parse(patch), clear is null ? null : [clear], HttpStatusCode.BadRequest);
        Assert.Equal("VALIDATION_FAILED", (string?)error["code"]);
        Assert.Equal(1, (int)(await app.Task(id))["version"]!);
    }

    [Fact]
    public async Task 缺少_expectedVersion_回_400()
    {
        using var app = new TestApp();
        var id = await app.Add("繳費");
        await app.Send(HttpMethod.Patch, $"/api/tasks/{id}", new { requestId = "r", patch = new { notes = "x" } }, HttpStatusCode.BadRequest);
        await app.Send(HttpMethod.Post, $"/api/tasks/{id}/status", new { requestId = "r", status = "Done" }, HttpStatusCode.BadRequest);
        await app.Send(HttpMethod.Post, $"/api/tasks/{id}/status", new { requestId = "r", expectedVersion = 1 }, HttpStatusCode.BadRequest);
    }

    [Fact(DisplayName = "A11 完成後重開回到 Todo，清空完成時間，歷程完整")]
    public async Task A11()
    {
        using var app = new TestApp();
        var id = await app.Add("更新憑證");
        app.Clock.Now = app.Clock.Now.AddHours(1);
        var done = (await app.SetStatus(id, 1, "Done"))["task"]!;
        Assert.Equal("2026-12-22T02:00:00Z", (string?)done["completedAtUtc"]);
        var reopened = (await app.SetStatus(id, 2, "Todo"))["task"]!;
        Assert.Equal("Todo", (string?)reopened["status"]);
        Assert.Null(reopened["completedAtUtc"]);
        var events = await app.Events(id);
        Assert.Equal(["Created", "StatusChanged", "StatusChanged"], events.Select(e => (string?)e!["type"]));
        Assert.Equal([1, 2, 3], events.Select(e => (int)e!["version"]!));
        Assert.Equal(["Inbox", "Done", "Todo"], events.Select(e => (string?)e!["changes"]!["status"]!["to"]));
    }

    [Theory(DisplayName = "A12 完成或取消後重啟仍查得狀態，並可重開")]
    [InlineData("Done", true)]
    [InlineData("Cancelled", false)]
    public async Task A12(string terminal, bool hasCompletedAt)
    {
        using var app = new TestApp();
        var id = await app.Add("更新憑證");
        await app.SetStatus(id, 1, terminal);
        app.Restart();
        var task = await app.Task(id);
        Assert.Equal(terminal, (string?)task["status"]);
        Assert.Equal(hasCompletedAt, task["completedAtUtc"] is not null);
        Assert.Equal(2, (await app.Events(id)).Count);
        await app.SetStatus(id, 2, "InProgress", HttpStatusCode.Conflict); // 須先明確重開
        Assert.Equal("Todo", (string?)(await app.SetStatus(id, 2, "Todo"))["task"]!["status"]);
    }

    [Fact]
    public async Task 重複完成不會覆蓋原完成時間()
    {
        using var app = new TestApp();
        var id = await app.Add("更新憑證");
        await app.SetStatus(id, 1, "Done");
        app.Clock.Now = app.Clock.Now.AddDays(1);
        var error = await app.SetStatus(id, 2, "Done", HttpStatusCode.Conflict);
        Assert.Equal("INVALID_STATUS_TRANSITION", (string?)error["code"]);
        Assert.Equal("2026-12-22T01:00:00Z", (string?)(await app.Task(id))["completedAtUtc"]);
    }

    [Theory]
    [InlineData("Someday,Done")] // 位元組合後恰為 Done
    [InlineData("InProgress,Done")]
    [InlineData("done")]
    [InlineData("5")]
    public async Task 狀態只接受單一且完整的名稱(string status)
    {
        using var app = new TestApp();
        var id = await app.Add("繳費");
        await app.SetStatus(id, 1, status, HttpStatusCode.BadRequest);
        Assert.Equal("Inbox", (string?)(await app.Task(id))["status"]);
    }

    [Fact]
    public async Task 待辦依自己的時區顯示與判斷逾期_修改其他欄位不影響時區()
    {
        using var app = new TestApp();
        var id = await app.Add("繳費", new { dueDate = "2026-12-22", timeZone = "America/New_York" });
        var task = (await app.Patch(id, 1, new { notes = "x" }))["task"]!;
        Assert.Equal("America/New_York", (string?)task["timeZone"]);
        app.Clock.Now = DateTimeOffset.Parse("2026-12-22T23:59:59-05:00");
        Assert.False((bool)(await app.Task(id))["isOverdue"]!);
        app.Clock.Now = DateTimeOffset.Parse("2026-12-23T00:00:00-05:00");
        Assert.True((bool)(await app.Task(id))["isOverdue"]!);
        var precise = (await app.Patch(id, 2, new { dueAt = "2026-12-24T01:00:00Z" }))["task"]!;
        Assert.Equal("2026-12-23T20:00:00-05:00", (string?)precise["dueAt"]);
    }

    [Theory]
    [InlineData("POST", "/api/tasks", """{"requestId":"r","title":"\ud800"}""")]
    [InlineData("POST", "/api/tasks", """{"requestId":"r","title":"x","status":"\ud800"}""")]
    [InlineData("PATCH", "/api/tasks/1", """{"requestId":"r","expectedVersion":1,"patch":{"\ud800":1}}""")]
    [InlineData("PATCH", "/api/tasks/1", """{"requestId":"r","expectedVersion":1,"patch":{"notes":"\ud800"}}""")]
    public async Task 無法解碼的文字回_400(string method, string url, string json)
    {
        using var app = new TestApp();
        await app.Add("繳費");
        // 直接送出原始文字，因為測試端的序列化器同樣無法處理這類內容。
        using var request = new HttpRequestMessage(new(method), url) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        using var response = await app.Http.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM TaskEvents"));
    }

    [Fact]
    public async Task 兩則原話各自保留說話日()
    {
        using var app = new TestApp();
        var id = await app.Add("確認 Linode 費用", new { dateHint = "下個月" });
        string Dates(JsonNode result) => $"{result["task"]!["dateHintRecordedOn"]} {result["task"]!["remindHintRecordedOn"]}";

        app.Clock.Now = DateTimeOffset.Parse("2027-01-05T09:00:00+08:00");
        Assert.Equal("2026-12-22 2027-01-05", Dates(await app.Patch(id, 1, new { remindHint = "明早八點" })));
        app.Clock.Now = DateTimeOffset.Parse("2027-01-06T09:00:00+08:00");
        Assert.Equal("2026-12-22 2027-01-05", Dates(await app.Patch(id, 2, new { notes = "x" })));
        Assert.Equal("2027-01-06 2027-01-05", Dates(await app.Patch(id, 3, new { dateHint = "下個月" })));
        // 可單獨更正說話日，但不可指定給已清除的原話
        Assert.Equal("2027-01-06 2027-01-04", Dates(await app.Patch(id, 4, new { remindHintRecordedOn = "2027-01-04" })));
        await app.Patch(id, 5, new { dateHintRecordedOn = "2027-01-04" }, ["dateHint"], HttpStatusCode.BadRequest);
    }
}
