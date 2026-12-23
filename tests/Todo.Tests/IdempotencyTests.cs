using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;

namespace Todo.Tests;

public class IdempotencyTests
{
    [Fact(DisplayName = "A03 相同 requestId 與內容重送回原結果，只有一筆事件")]
    public async Task A03()
    {
        using var app = new TodoApp();
        var first = await app.Create("繳費", new { dueDate = "2026-12-26" }, requestId: "r1");
        app.Clock.Now = app.Clock.Now.AddDays(30);
        var again = await app.Create("繳費", new { dueDate = "2026-12-26" }, requestId: "r1");
        Assert.Equal(first.ToJsonString(), again.ToJsonString());
        Assert.Single(await app.Events((int)first["task"]!["id"]!));
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM Tasks"));
    }

    [Fact(DisplayName = "A04 相同 requestId、不同內容回 409")]
    public async Task A04()
    {
        using var app = new TodoApp();
        await app.Create("繳費", requestId: "r1");
        var error = await app.Create("繳電費", requestId: "r1", expect: HttpStatusCode.Conflict);
        Assert.Equal("REQUEST_ID_REUSED", (string?)error["code"]);
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM Tasks"));
    }

    [Fact]
    public async Task 相同_requestId_用於另一筆待辦或另一種操作時回_409()
    {
        using var app = new TodoApp();
        var a = await app.Add("甲");
        var b = await app.Add("乙");
        await app.Patch(a, 1, new { notes = "x" }, requestId: "r1");
        await app.Patch(b, 1, new { notes = "x" }, requestId: "r1", expect: HttpStatusCode.Conflict);
        await app.Create("丙", requestId: "r1", expect: HttpStatusCode.Conflict);
        Assert.Equal(1, (int)(await app.Task(b))["version"]!);
    }

    [Fact(DisplayName = "A05 不同 requestId 於 10 分鐘內同標題仍新增並提示")]
    public async Task A05()
    {
        using var app = new TodoApp();
        var first = await app.Add("繳費");
        app.Clock.Now = app.Clock.Now.AddMinutes(10);
        var second = await app.Create(" 繳費 ");
        Assert.Equal([first], second["possibleDuplicates"]!.AsArray().Select(i => (int)i!));
        Assert.NotEqual(first, (int)second["task"]!["id"]!);
    }

    [Fact]
    public async Task 超過_10_分鐘或已完成的同名事項不提示()
    {
        using var app = new TodoApp();
        await app.Add("繳費");
        app.Clock.Now = app.Clock.Now.AddMinutes(10).AddSeconds(1);
        var second = await app.Create("繳費");
        Assert.Empty(second["possibleDuplicates"]!.AsArray());
        await app.SetStatus((int)second["task"]!["id"]!, 1, "Done");
        Assert.Empty((await app.Create("繳費"))["possibleDuplicates"]!.AsArray());
    }

    [Fact(DisplayName = "A06 另一客戶端已改期限，舊版本更新回 409 並保留新期限")]
    public async Task A06()
    {
        using var app = new TodoApp();
        var id = await app.Add("繳費", new { dueDate = "2026-12-24" });
        await app.Patch(id, 1, new { dueDate = "2026-12-25" }, http: app.As(TodoApp.Claude));
        var error = await app.Patch(id, 1, new { dueDate = "2026-12-31" }, expect: HttpStatusCode.Conflict);
        Assert.Equal("VERSION_CONFLICT", (string?)error["code"]);
        var task = await app.Task(id);
        Assert.Equal("2026-12-25", (string?)task["dueDate"]);
        Assert.Equal(2, (int)task["version"]!);
    }

    [Fact]
    public async Task 更新成功後重送原請求回原結果而非版本衝突()
    {
        using var app = new TodoApp();
        var id = await app.Add("繳費");
        var first = await app.Patch(id, 1, new { notes = "x" }, requestId: "r1");
        await app.Patch(id, 2, new { notes = "y" });
        var again = await app.Patch(id, 1, new { notes = "x" }, requestId: "r1");
        Assert.Equal(first.ToJsonString(), again.ToJsonString());
        Assert.Equal("y", (string?)(await app.Task(id))["notes"]);
    }

    [Fact]
    public async Task 同時重送同一新增請求只建立一筆()
    {
        using var app = new TodoApp();
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => app.Create("繳費", requestId: "r1")));
        Assert.Single(results.Select(r => (int)r["task"]!["id"]!).Distinct());
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM Tasks"));
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM TaskEvents"));
    }

    [Fact]
    public async Task 同時以相同版本更新只有一個成功()
    {
        using var app = new TodoApp();
        var id = await app.Add("繳費");
        var statuses = await Task.WhenAll(Enumerable.Range(0, 12).Select(async i =>
            (await app.Http.PatchAsJsonAsync($"/api/tasks/{id}",
                new { requestId = $"r{i}", expectedVersion = 1, patch = new { notes = $"n{i}" } })).StatusCode));
        Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(11, statuses.Count(s => s == HttpStatusCode.Conflict));
        Assert.Equal(2, (int)(await app.Task(id))["version"]!);
        Assert.Equal(2, (await app.Events(id)).Count);
    }

    [Theory(DisplayName = "A16 寫入途中發生錯誤時全部回滾")]
    [InlineData("TaskEvents")]
    [InlineData("RequestRecords")]
    public async Task A16(string failingTable)
    {
        using var app = new TodoApp();
        var id = await app.Add("繳費");
        // 以資料庫觸發器製造真實的寫入失敗，不在服務內留測試用的掛點。
        Execute(app, $"CREATE TRIGGER fail BEFORE INSERT ON {failingTable} BEGIN SELECT RAISE(ABORT, 'fault'); END");
        await app.Create("新事項", requestId: "r1", expect: HttpStatusCode.InternalServerError);
        await app.Patch(id, 1, new { notes = "x" }, requestId: "r2", expect: HttpStatusCode.InternalServerError);
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM Tasks"));
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM TaskEvents"));
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM RequestRecords"));
        Assert.Equal(1, (int)(await app.Task(id))["version"]!);

        Execute(app, "DROP TRIGGER fail");
        await app.Create("新事項", requestId: "r1");
    }

    [Theory]
    [InlineData("""{"title":"缺識別碼"}""")]
    [InlineData("""{"title":"空識別碼","requestId":" "}""")]
    [InlineData("""{"requestId":"r1"}""")]
    [InlineData("""[]""")]
    [InlineData("""{"title":""")]
    public async Task 缺少必填欄位或_JSON_錯誤回_400(string json)
    {
        using var app = new TodoApp();
        using var response = await app.Http.PostAsync("/api/tasks", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("VALIDATION_FAILED", await response.Content.ReadAsStringAsync());
    }

    /// <summary>以獨立連線執行 SQL，模擬服務以外的資料庫狀態。</summary>
    static void Execute(TodoApp app, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={app.DatabasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
