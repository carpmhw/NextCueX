using System.Net;

namespace NextCueX.Tests;

public class AccessTests
{
    [Fact(DisplayName = "A17 無 token、錯誤 token、唯讀寫入依序回 401、401、403")]
    public async Task A17()
    {
        using var app = new TestApp();
        var id = await app.Add("繳費");
        foreach (var token in new[] { null, "wrong", TestApp.ChatGpt.Token + "x", TestApp.ChatGpt.Token[..^1] })
        {
            var http = app.WithToken(token);
            foreach (var url in new[] { "/api/tasks", $"/api/tasks/{id}", $"/api/tasks/{id}/events", "/api/summary", "/api/review?rule=Inbox" })
                Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsync("/api/tasks", null)).StatusCode);
        }

        var viewer = app.As(TestApp.Viewer);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/api/tasks/{id}")).StatusCode);
        await Forbidden(app, HttpMethod.Post, "/api/tasks", new { title = "x", requestId = "r" });
        await Forbidden(app, HttpMethod.Patch, $"/api/tasks/{id}", new { requestId = "r", expectedVersion = 1, patch = new { notes = "x" } });
        await Forbidden(app, HttpMethod.Post, $"/api/tasks/{id}/status", new { requestId = "r", expectedVersion = 1, status = "Done" });
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM TaskEvents"));
    }

    /// <summary>以唯讀客戶端送出寫入請求並確認被拒。</summary>
    static async Task Forbidden(TestApp app, HttpMethod method, string url, object body)
    {
        using var request = new HttpRequestMessage(method, url) { Content = System.Net.Http.Json.JsonContent.Create(body) };
        Assert.Equal(HttpStatusCode.Forbidden, (await app.As(TestApp.Viewer).SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task 健康檢查可匿名且只回存活狀態()
    {
        using var app = new TestApp();
        await app.Add("機密標題");
        var response = await app.WithToken(null).GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("OK", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task 歷程記錄各客戶端名稱_輪替_token_後名稱不變()
    {
        using var app = new TestApp();
        var id = await app.Add("繳費");
        await app.Patch(id, 1, new { notes = "x" }, http: app.As(TestApp.Claude));
        var claude = await app.Client("claude");
        var reset = await app.Manage(clients => clients.ResetTokenAsync(claude.Id, new(TestApp.NewId(), claude.Version), default));
        var rotated = TestApp.Claude with { Token = reset.Token! };
        await app.Patch(id, 2, new { notes = "y" }, http: app.As(rotated));

        var events = await app.Events(id);
        Assert.Equal(["chatgpt", "claude", "claude"], events.Select(e => (string?)e!["client"]));
        Assert.Equal("x", (string?)events[2]!["changes"]!["notes"]!["from"]);
        Assert.Equal("y", (string?)events[2]!["changes"]!["notes"]!["to"]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.As(TestApp.Claude).GetAsync("/api/tasks")).StatusCode);
        Assert.DoesNotContain("token-", events.ToJsonString());
    }

    [Fact]
    public async Task 單獨撤銷一個客戶端不影響其他()
    {
        using var app = new TestApp();
        var id = await app.Add("繳費");
        await app.Patch(id, 1, new { notes = "x" }, http: app.As(TestApp.Claude));
        await app.Remove("claude");
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.As(TestApp.Claude).GetAsync("/api/tasks")).StatusCode);
        await app.Patch(id, 2, new { notes = "y" });
        Assert.Equal(["chatgpt", "claude", "chatgpt"], (await app.Events(id)).Select(e => (string?)e!["client"]));
    }

    [Fact]
    public void 未設定任何客戶端時拒絕啟動() => Assert.Contains("NextCueX:Clients", TestApp.StartupFailure().Message);

    [Theory]
    [InlineData("a", "secret-1", "ReadWrite", "A", "secret-2", "ReadOnly")]       // 名稱重複（不分大小寫）
    [InlineData("a", "secret-1", "ReadWrite", "b", "secret-1", "ReadOnly")]       // token 重複
    [InlineData("a", "secret-1", "ReadWrite", "System", "secret-2", "ReadOnly")]  // 保留名稱
    [InlineData("a", "secret-1", "ReadWrite", " ", "secret-2", "ReadOnly")]
    [InlineData("a", "secret-1", "ReadWrite", "b", " ", "ReadOnly")]
    [InlineData("a", "secret-1", "ReadWrite", "b", "secret-2", "Admin")]
    [InlineData("a", "secret-1", "ReadWrite", "b", "secret-2", "")]
    public void 客戶端設定有誤時拒絕啟動且不顯示_token(string name1, string token1, string access1, string name2, string token2, string access2)
    {
        var error = TestApp.StartupFailure(
            ("NextCueX:Clients:0:Name", name1), ("NextCueX:Clients:0:Token", token1), ("NextCueX:Clients:0:Access", access1),
            ("NextCueX:Clients:1:Name", name2), ("NextCueX:Clients:1:Token", token2), ("NextCueX:Clients:1:Access", access2));
        Assert.Contains("NextCueX:Clients:1", error.Message);
        Assert.DoesNotContain("secret-", error.ToString());
    }

    [Fact]
    public async Task 可由_secret_檔讀取_token()
    {
        var file = Path.GetTempFileName();
        await File.WriteAllTextAsync(file, "token-from-file\n");
        using var app = new TestApp(TestApp.ChatGpt, new TestClient("file", "token-from-file", TokenFile: file));
        var response = await app.WithToken("token-from-file").GetAsync("/api/tasks");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var both = TestApp.StartupFailure(
            ("NextCueX:Clients:0:Name", "a"), ("NextCueX:Clients:0:Token", "secret-1"), ("NextCueX:Clients:0:TokenFile", file), ("NextCueX:Clients:0:Access", "ReadOnly"));
        Assert.Contains("NextCueX:Clients:0", both.Message);
        File.Delete(file);
    }

    [Fact]
    public async Task 日誌不含_token_與待辦內容()
    {
        using var app = new TestApp();
        var id = await app.Add("機密標題", new { notes = "機密備註" });
        await app.Patch(id, 9, new { notes = "機密修改" }, expect: HttpStatusCode.Conflict);
        await app.Create("機密錯誤", new { priority = "機密值" }, HttpStatusCode.BadRequest);
        await app.WithToken("wrong-token-value").GetAsync("/api/tasks");
        await app.Get("/api/tasks");
        await app.Get("/api/review?rule=Project&project=" + Uri.EscapeDataString("機密專案"));
        Assert.NotEmpty(app.Logs.Text);
        Assert.DoesNotContain("token-", app.Logs.Text);
        Assert.DoesNotContain("wrong-token-value", app.Logs.Text);
        Assert.DoesNotContain("機密", app.Logs.Text);
    }
}
