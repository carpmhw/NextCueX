using System.Net;
using System.Text.Json.Nodes;

namespace NextCueX.Tests;

/// <summary>同一個程序內啟停與切換目的地，不重新啟動服務。</summary>
public class NotificationSwitchTests
{
    const string Other = "https://ntfy.example.com";
    const string At10 = "2026-12-22T10:00:00+08:00";

    static Task<JsonNode> Remind(TestApp app, int taskId, string at = At10, HttpStatusCode expect = HttpStatusCode.Created) =>
        app.Send(HttpMethod.Post, "/api/reminders", new { requestId = TestApp.NewId(), taskId, remindAt = at }, expect);

    /// <summary>將時鐘設到指定時刻並執行一輪排程。</summary>
    static Task At(TestApp app, string time)
    {
        app.Clock.Now = DateTimeOffset.Parse(time);
        return app.Dispatch();
    }

    static string Statuses(TestApp app) => app.Sql<string>("SELECT group_concat(Status) FROM (SELECT Status FROM Reminders ORDER BY Id)");

    [Fact]
    public async Task 反覆啟停_REST_MCP_清單與呼叫都在下一次請求套用()
    {
        using var app = new TestApp();
        var id = await app.Add("備份");
        await using var mcp = await app.Mcp();
        for (var i = 0; i < 2; i++)
        {
            Assert.DoesNotContain(await mcp.ListToolsAsync(), t => t.Name.Contains("reminder"));
            var refused = await mcp.CallToolAsync("list_reminders");
            Assert.True(refused.IsError);
            Assert.Contains("REMINDERS_DISABLED", ((ModelContextProtocol.Protocol.TextContentBlock)refused.Content[0]).Text);
            Assert.Equal("REMINDERS_DISABLED", (string?)(await Remind(app, id, expect: HttpStatusCode.Conflict))["code"]);

            await (i == 0 ? app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token) : app.Configure(enabled: true));
            Assert.Equal(3, (await mcp.ListToolsAsync()).Count(t => t.Name.Contains("reminder")));
            Assert.NotEqual(true, (await mcp.CallToolAsync("list_reminders")).IsError);
            await Remind(app, id);
            await app.Configure(enabled: false);
        }
    }

    [Fact]
    public async Task 首次啟用後背景排程自動開始_不需重新啟動()
    {
        using var app = new TestApp();
        app.Clock.Fire(TimeSpan.FromSeconds(10)); // 停用時照常檢查，但不處理
        await app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        await Remind(app, await app.Add("備份"));
        app.Clock.Now = DateTimeOffset.Parse(At10);
        for (var i = 0; i < 200 && app.Ntfy.Received.Count == 0; i++)
        {
            app.Clock.Fire(TimeSpan.FromSeconds(10));
            await Task.Delay(25);
        }
        Assert.Equal(["待辦提醒|備份"], app.Ntfy.Messages);
    }

    [Theory]
    [InlineData("2026-12-23T10:00:00+08:00", "待辦提醒（原定 12/22 10:00）|備份", "Sent")]
    [InlineData("2026-12-23T10:00:01+08:00", "漏送的提醒 1 筆|・12/22 10:00 備份", "Missed")]
    public async Task 停用期間凍結_恢復後以二十四小時為界補送或列入漏送(string resumed, string message, string status)
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        await app.Configure(enabled: false);
        await At(app, "2026-12-22T10:30:00+08:00");
        Assert.Equal("Pending", Statuses(app));
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM Deliveries"));
        await app.Configure(enabled: true);
        await At(app, resumed);
        Assert.Equal([message], app.Ntfy.Messages);
        Assert.Equal(status, Statuses(app));
    }

    [Fact]
    public async Task 重試中的投遞在停用時保留_恢復後沿用原投遞鍵與次數_已送出的不重送()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("甲"));
        await At(app, At10);
        await Remind(app, await app.Add("乙"), "2026-12-22T11:00:00+08:00");
        app.Ntfy.LoseResponse = true;
        await At(app, "2026-12-22T11:00:00+08:00");
        app.Ntfy.LoseResponse = false;
        await app.Configure(enabled: false);
        await At(app, "2026-12-22T12:00:00+08:00");
        Assert.Equal("1|Unknown", app.Sql<string>("SELECT Attempts || '|' || Status FROM Deliveries WHERE Id=2"));
        Assert.Equal("Sent,Unknown", Statuses(app));
        await app.Configure(enabled: true);
        await At(app, "2026-12-22T12:00:10+08:00");
        Assert.Equal(["reminder-1-v1", "reminder-2-v1", "reminder-2-v1"], app.Ntfy.Keys);
        Assert.Equal("2|Sent", app.Sql<string>("SELECT Attempts || '|' || Status FROM Deliveries WHERE Id=2"));
    }

    [Fact]
    public async Task 早報偏好在停用後保留_時段內恢復才補送()
    {
        using var app = TestApp.WithReminders(("NextCueX:Summary:Daily", "true"));
        await app.Configure(enabled: false);
        await At(app, "2026-12-23T08:00:00+08:00");
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM Deliveries"));
        await app.Configure(enabled: true);
        await At(app, "2026-12-23T11:59:59+08:00");
        Assert.Equal(["daily-2026-12-23"], app.Ntfy.Keys);
        Assert.Equal(FakeNtfy.ExpectedUserAgent, Assert.Single(app.Ntfy.UserAgents));
        await app.Configure(enabled: false);
        await At(app, "2026-12-24T08:00:00+08:00");
        await app.Configure(enabled: true);
        await At(app, "2026-12-24T12:00:00+08:00");
        Assert.Single(app.Ntfy.Received);
    }

    [Fact]
    public async Task 送出途中切換目的地_該筆依原結果結算_後續改送新目的地()
    {
        using var app = TestApp.WithReminders();
        app.Ntfy.Accepted.Add($"{Other}|Bearer tk_new");
        await Remind(app, await app.Add("甲"));
        await Remind(app, await app.Add("乙"));
        app.Ntfy.During = async () =>
        {
            app.Ntfy.During = null;
            await app.Configure(url: Other, topic: "new", token: "tk_new", access: true, id: "id.access", secret: "secret-1");
        };
        await At(app, At10);
        Assert.Equal(["POST http://ntfy/||", $"POST {Other}/|id.access|secret-1"], app.Ntfy.Requests);
        Assert.Equal([FakeNtfy.ExpectedUserAgent, FakeNtfy.ExpectedUserAgent], app.Ntfy.UserAgents);
        Assert.Equal(["todo", "new"], app.Ntfy.Received.Select(r => (string)r["topic"]!));
        Assert.Equal("Sent,Sent", Statuses(app));
        await At(app, "2026-12-22T11:00:00+08:00");
        Assert.Equal(2, app.Ntfy.Requests.Count); // 切換不會重送已完成的投遞
    }

    [Theory]
    [InlineData(false, "Sent,Pending")]
    [InlineData(true, "Unknown,Pending")]
    public async Task 送出途中停用_該筆依原結果結算_其餘不再開始(bool lost, string expected)
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("甲"));
        await Remind(app, await app.Add("乙"));
        app.Ntfy.LoseResponse = lost;
        app.Ntfy.During = () => app.Configure(enabled: false);
        await At(app, At10);
        app.Ntfy.During = null;
        await At(app, "2026-12-22T11:00:00+08:00");
        Assert.Single(app.Ntfy.Received);
        Assert.Equal(expected, Statuses(app));
        Assert.Equal("0", app.Sql<string>("SELECT Attempts FROM Deliveries WHERE Id=2"));
    }

    [Fact]
    public async Task 執行期間金鑰遺失時不消耗嘗試次數_恢復後送出()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        Directory.Move(app.KeyPath, app.KeyPath + "-kept");
        await Assert.ThrowsAsync<NextCueX.Core.TodoException>(() => At(app, At10));
        Assert.Equal("0", app.Sql<string>("SELECT Attempts FROM Deliveries"));
        Directory.Delete(app.KeyPath, true);
        Directory.Move(app.KeyPath + "-kept", app.KeyPath);
        await app.Dispatch();
        Assert.Equal("Sent", Statuses(app));
    }
}
