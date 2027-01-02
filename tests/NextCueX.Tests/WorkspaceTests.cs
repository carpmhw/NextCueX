using System.Net;

namespace NextCueX.Tests;

/// <summary>手機頁的開放條件與所需的唯讀資料。畫面操作由 WorkspacePageTests 以瀏覽器驗證。</summary>
public class WorkspaceTests
{
    // 頁面使用的指令碼。瀏覽器案例會核對實際載入的檔案與此一致，新增模組時才不會漏驗。
    internal static readonly string[] Scripts = ["/app.js", "/js/api.js", "/js/ui.js", "/js/tasks.js", "/js/filter.js", "/js/organize.js", "/js/reminders.js", "/js/reminder-sheet.js", "/js/editor.js", "/js/conflict.js"];
    static readonly string[] Files = ["/", "/index.html", .. Scripts, "/app.css", "/digits.ttf",
        "/icon.svg", "/icon-dark.svg", "/apple-touch-icon.png", "/icon-192.png"];

    [Fact]
    public async Task 未設定允許來源時不提供手機頁()
    {
        using var app = new TestApp();
        foreach (var file in Files)
            Assert.Equal(HttpStatusCode.NotFound, (await app.WithToken(null).GetAsync(file)).StatusCode);
    }

    [Fact]
    public async Task 只在允許的網址提供手機頁_其他可連線的網域仍為_404()
    {
        using var app = new TestApp { Settings = [("NextCueX:AllowedHosts", "localhost;todo.example"), ("NextCueX:AllowedOrigins", "http://localhost")] };
        app.Restart();
        foreach (var file in Files)
        {
            var response = await app.WithToken(null).GetAsync(file);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{file} 回 {(int)response.StatusCode}");
            Assert.Equal("no-cache", response.Headers.CacheControl?.ToString());
            Assert.StartsWith("default-src 'none'", response.Headers.GetValues("Content-Security-Policy").Single());
            Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
            // 類型不符時，瀏覽器會拒絕執行模組。
            if (Scripts.Contains(file))
                Assert.Equal("text/javascript", response.Content.Headers.ContentType?.MediaType);

            using var remote = new HttpRequestMessage(HttpMethod.Get, file) { Headers = { Host = "todo.example" } };
            Assert.Equal(HttpStatusCode.NotFound, (await app.WithToken(null).SendAsync(remote)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.WithToken(null).GetAsync("/api/tasks")).StatusCode);
    }

    [Fact]
    public async Task 近期異動只列各待辦一天內的最後一次_並附上自己的名稱()
    {
        using var app = new TestApp();
        await app.Add("一天前新增");
        app.Clock.Now += TimeSpan.FromHours(20);
        var changed = await app.Add("後來被修改");
        await app.Patch(changed, 1, new { notes = "x" }, http: app.As(TestApp.Claude));
        app.Clock.Now += TimeSpan.FromHours(5);
        var done = await app.Add("後來完成");
        await app.SetStatus(done, 1, "Done");

        var changes = await app.Send(HttpMethod.Get, "/api/changes", http: app.As(TestApp.Viewer));
        Assert.Equal("viewer", (string?)changes["client"]);
        Assert.Equal([$"{changed} Updated claude 2026-12-22T21:00:00Z", $"{done} StatusChanged chatgpt 2026-12-23T02:00:00Z"],
            changes["items"]!.AsArray().Select(i => $"{i!["taskId"]} {i["type"]} {i["client"]} {i["occurredAtUtc"]}"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.WithToken(null).GetAsync("/api/changes")).StatusCode);
    }

    /// <summary>查詢一個獨立檢視，回傳編號並核對總數。只用於單頁的資料。</summary>
    static async Task<int[]> View(TestApp app, string view)
    {
        var page = await app.Get($"/api/workspace/tasks?view={view}");
        int[] ids = [.. page["items"]!.AsArray().Select(i => (int)i!["id"]!)];
        Assert.Equal(ids.Length, (int)page["total"]!);
        return ids;
    }

    [Fact]
    public async Task 同時符合多項條件的待辦在各檢視都列出_摘要仍只歸一組()
    {
        using var app = new TestApp();
        var id = await app.Add("等廠商", new { status = "Waiting", dueDate = "2026-12-21", reviewDate = "2026-12-22" });
        var later = await app.Add("期限較晚但今天回顧", new { dueDate = "2026-12-31", reviewDate = "2026-12-22" }); // 摘要不列
        Assert.Equal([id, later], await View(app, "review"));
        Assert.Equal([id], await View(app, "overdue"));
        Assert.Equal([$"waiting:{id}"], await app.Summary());

        await app.SetStatus(id, 1, "Done");
        Assert.Equal([later], await View(app, "review"));
        Assert.Empty(await View(app, "overdue"));
    }

    [Fact]
    public async Task 待回顧依台北日期判斷_依回顧日再依編號排列_不含已結束()
    {
        using var app = new TestApp();
        var today = await app.Add("今天", new { reviewDate = "2026-12-22" });
        var early = await app.Add("較早", new { reviewDate = "2026-12-01", status = "Someday" });
        var again = await app.Add("也是今天", new { reviewDate = "2026-12-22", status = "InProgress" });
        var tomorrow = await app.Add("明天", new { reviewDate = "2026-12-23" });
        await app.Add("沒有回顧日");
        foreach (var status in new[] { "Done", "Cancelled" })
            await app.SetStatus(await app.Add(status, new { reviewDate = "2026-12-22" }), 1, status);

        Assert.Equal([early, today, again], await View(app, "review"));
        app.Clock.Now = DateTimeOffset.Parse("2026-12-22T23:59:59+08:00");
        Assert.Equal([early, today, again], await View(app, "review"));
        app.Clock.Now = DateTimeOffset.Parse("2026-12-23T00:00:00+08:00");
        Assert.Equal([early, today, again, tomorrow], await View(app, "review"));
        Assert.Equal("2026-12-23", (string?)(await app.Get("/api/workspace/tasks?view=review"))["serverToday"]);
    }

    [Fact]
    public async Task 逾期檢視與各筆的逾期判斷一致_含精確時刻與其他時區()
    {
        using var app = new TestApp();
        var exact = await app.Add("此刻到期", new { dueAt = "2026-12-22T09:00:00+08:00" });
        var past = await app.Add("一秒前到期", new { dueAt = "2026-12-22T08:59:59+08:00" });
        var yesterday = await app.Add("昨天", new { dueDate = "2026-12-21" });
        var today = await app.Add("今天", new { dueDate = "2026-12-22" });
        var abroad = await app.Add("紐約的昨天", new { dueDate = "2026-12-21", timeZone = "America/New_York" }); // 台北 12/22 13:00 才過期
        await app.Add("沒有期限");
        await app.SetStatus(await app.Add("已完成", new { dueDate = "2026-12-01" }), 1, "Done");

        foreach (var (now, expected) in new (string, int[])[]
        {
            ("2026-12-22T09:00:00+08:00", [yesterday, past]),
            ("2026-12-22T09:00:01+08:00", [yesterday, past, exact]),
            ("2026-12-22T12:59:59+08:00", [yesterday, past, exact]),
            ("2026-12-22T13:00:00+08:00", [yesterday, past, exact, abroad]),
            ("2026-12-22T23:59:59+08:00", [yesterday, past, exact, abroad]),
            ("2026-12-23T00:00:00+08:00", [yesterday, past, exact, abroad, today]),
        })
        {
            app.Clock.Now = DateTimeOffset.Parse(now);
            Assert.Equal(expected, await View(app, "overdue"));
            var all = (await app.Get("/api/tasks"))["items"]!.AsArray();
            Assert.Equal(expected.Order(), all.Where(t => (bool)t!["isOverdue"]!).Select(t => (int)t!["id"]!).Order());
        }
    }

    [Fact]
    public async Task 專案檢視跨頁時同專案相鄰_沒有專案的排最後_各頁不重複也不遺漏()
    {
        using var app = new TestApp();
        var none = await app.Add("沒有專案");
        var b1 = await app.Add("乙一", new { project = "B", status = "Someday" });
        var a1 = await app.Add("甲一", new { project = "A", dueDate = "2026-12-30" });
        var b2 = await app.Add("乙二", new { project = "B", status = "Waiting" });
        var a2 = await app.Add("甲二", new { project = "A" });
        await app.SetStatus(await app.Add("已完成", new { project = "A" }), 1, "Done");

        var seen = new List<int>();
        for (var number = 1; number <= 4; number++)
        {
            var page = await app.Get($"/api/workspace/tasks?view=projects&page={number}&pageSize=2");
            Assert.Equal((5, number, 2), ((int)page["total"]!, (int)page["page"]!, (int)page["pageSize"]!));
            seen.AddRange(page["items"]!.AsArray().Select(i => (int)i!["id"]!));
        }
        Assert.Equal([a1, a2, b1, b2, none], seen);
    }

    [Theory]
    [InlineData("")]
    [InlineData("?view=unknown")]
    [InlineData("?view=Review")]
    [InlineData("?view=0")]
    [InlineData("?view=review&page=0")]
    [InlineData("?view=review&page=1000001")]
    [InlineData("?view=overdue&pageSize=0")]
    [InlineData("?view=projects&pageSize=101")]
    [InlineData("?view=review&page=abc")]
    public async Task 無效的檢視或分頁回_400(string query)
    {
        using var app = new TestApp();
        Assert.Equal("VALIDATION_FAILED", (string?)(await app.Get("/api/workspace/tasks" + query, HttpStatusCode.BadRequest))["code"]);
    }

    [Fact]
    public async Task 獨立檢視須登入_唯讀即可查詢()
    {
        using var app = new TestApp();
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.WithToken(null).GetAsync("/api/workspace/tasks?view=review")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.As(TestApp.Viewer).GetAsync("/api/workspace/tasks?view=review")).StatusCode);
    }
}
