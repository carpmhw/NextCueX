using System.Net;

namespace NextCueX.Tests;

/// <summary>手機頁的開放條件與所需的唯讀資料。畫面操作由 WorkspacePageTests 以瀏覽器驗證。</summary>
public class WorkspaceTests
{
    // 頁面使用的指令碼。瀏覽器案例會核對實際載入的檔案與此一致，新增模組時才不會漏驗。
    internal static readonly string[] Scripts = ["/app.js", "/js/api.js", "/js/ui.js", "/js/tasks.js", "/js/reminders.js", "/js/reminder-sheet.js", "/js/editor.js", "/js/conflict.js"];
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
}
