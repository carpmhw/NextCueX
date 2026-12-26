using System.Net;
using NextCueX.Core;

namespace NextCueX.Tests;

/// <summary>後台對通知設定的修改與測試，核對請求紀錄、管理紀錄與實際發出的請求。</summary>
public class NotificationServiceTests
{
    /// <summary>尚未啟用但已完整設定的服務。</summary>
    static async Task<TestApp> Configured()
    {
        var app = new TestApp();
        await app.Configure(false, "http://ntfy", "todo", FakeNtfy.Token);
        return app;
    }

    static string Audit(TestApp app, string action) =>
        app.Sql<string>($"SELECT group_concat(Result) FROM (SELECT Result FROM AuditEntries WHERE Action='{action}' ORDER BY Id)");

    static async Task<string> Fails(TestApp app, Func<NotificationService, Task> action) =>
        (await Assert.ThrowsAsync<TodoException>(() => app.Notify(async n => { await action(n); return 0; }))).Code;

    [Fact]
    public async Task 重送得到原結果_版本過期不覆蓋_識別碼不可換內容()
    {
        using var app = await Configured();
        var command = new UpdateNotifications("r1", 1, true, "http://ntfy", "other");
        var first = await app.Notify(n => n.UpdateAsync(command, default));
        Assert.Equal((2, true, "other"), (first.Version, first.Enabled, first.Topic));
        Assert.Equal(first, await app.Notify(n => n.UpdateAsync(command, default)));
        Assert.Equal("REQUEST_ID_REUSED", await Fails(app, n => n.UpdateAsync(command with { Topic = "third" }, default)));
        Assert.Equal("VERSION_CONFLICT", await Fails(app, n => n.UpdateAsync(command with { RequestId = "r2" }, default)));
        Assert.Equal("VALIDATION_FAILED", await Fails(app, n => n.UpdateAsync(command with { RequestId = "r3", ExpectedVersion = null }, default)));
        Assert.Equal("NOTIFY_TOPIC_INVALID", await Fails(app, n => n.UpdateAsync(new("r4", 2, Topic: "a/b"), default)));
        Assert.Equal(first, await app.Notify(n => n.GetAsync(default)));
        Assert.Equal("OK,OK,REQUEST_ID_REUSED,VERSION_CONFLICT,VALIDATION_FAILED,NOTIFY_TOPIC_INVALID", Audit(app, "UpdateNotifications"));
    }

    [Fact]
    public async Task 請求紀錄_管理紀錄與日誌都不含憑證()
    {
        using var app = new TestApp();
        await app.Configure(true, "https://ntfy.example.com", "todo", "tk_plain", true, "plain-id.access", "plain-secret");
        app.Ntfy.Accepted.Add("https://ntfy.example.com|Bearer tk_plain");
        await app.Notify(n => n.TestConnectionAsync(new("r1", 1), default));
        app.Ntfy.Body = "上游的原始內容";
        await app.Notify(n => n.SendTestAsync(new("r2", 1), default));
        var stored = app.Sql<string>("SELECT group_concat(ContentHash || ResponseJson) FROM AdminRequests")
            + app.Sql<string>("SELECT group_concat(Action || Target || ifnull(Detail, '') || Result) FROM AuditEntries") + app.Logs.Text;
        foreach (var secret in new[] { "tk_plain", "plain-id", "plain-secret", "上游的原始內容" })
            Assert.DoesNotContain(secret, stored);
        Assert.Equal("版本 1", app.Sql<string>("SELECT Detail FROM AuditEntries WHERE Action='SendTestNotification'"));
    }

    [Fact]
    public async Task 停用時仍可測試_不影響提醒與投遞()
    {
        using var app = await Configured();
        Assert.Equal(new(NotificationTestOutcome.Succeeded, 1), await app.Notify(n => n.TestConnectionAsync(new("r1", 1), default)));
        Assert.Empty(app.Ntfy.Received);
        Assert.Equal(new(NotificationTestOutcome.Succeeded, 1), await app.Notify(n => n.SendTestAsync(new("r2", 1), default)));
        Assert.Single(app.Ntfy.Received);
        await app.Dispatch();
        Assert.Single(app.Ntfy.Received);
        Assert.Equal(0, app.Sql<int>("SELECT (SELECT COUNT(*) FROM Deliveries) + (SELECT COUNT(*) FROM Reminders)"));
        Assert.Equal("OK", Audit(app, "SendTestNotification"));
    }

    [Fact]
    public async Task 同一測試請求只發布一次_重送讀取既有結果()
    {
        using var app = await Configured();
        app.Ntfy.Status = HttpStatusCode.Forbidden;
        var first = await app.Notify(n => n.SendTestAsync(new("r1", 1), default));
        Assert.Equal(NotificationTestOutcome.Rejected, first.Outcome);
        app.Ntfy.Status = HttpStatusCode.OK;
        Assert.Equal(first, await app.Notify(n => n.SendTestAsync(new("r1", 1), default)));
        Assert.Single(app.Ntfy.Received);
        Assert.Equal("NOTIFY_REJECTED", Audit(app, "SendTestNotification"));
    }

    [Fact]
    public async Task 測試途中重送或中斷時結果為未知_不再發布()
    {
        using var app = await Configured();
        NotificationTestResult? again = null;
        app.Ntfy.During = async () => again = await app.Notify(n => n.SendTestAsync(new("r1", 1), default));
        Assert.Equal(NotificationTestOutcome.Succeeded, (await app.Notify(n => n.SendTestAsync(new("r1", 1), default))).Outcome);
        Assert.Equal(NotificationTestOutcome.Unknown, again!.Outcome);
        Assert.Single(app.Ntfy.Received);

        app.Ntfy.During = () => throw new InvalidOperationException("模擬服務在連線途中停止");
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.Notify(n => n.SendTestAsync(new("r2", 1), default)));
        app.Ntfy.During = null;
        Assert.Equal(NotificationTestOutcome.Unknown, (await app.Notify(n => n.SendTestAsync(new("r2", 1), default))).Outcome);
        Assert.Equal(2, app.Ntfy.Received.Count);
        Assert.Equal("OK,NOTIFY_UNKNOWN", Audit(app, "SendTestNotification"));
    }

    [Fact]
    public async Task 上游逾時的測試結果為未知()
    {
        using var app = await Configured();
        app.Ntfy.Hang = true;
        app.Ntfy.During = () =>
        {
            _ = Task.Run(async () => { await Task.Delay(100); app.Clock.Fire(TimeSpan.FromSeconds(15)); });
            return Task.CompletedTask;
        };
        Assert.Equal(NotificationTestOutcome.Unknown, (await app.Notify(n => n.SendTestAsync(new("r1", 1), default))).Outcome);
        Assert.Single(app.Ntfy.Received);
    }

    [Fact]
    public async Task 未設定或版本過期時不外連()
    {
        using var app = new TestApp();
        Assert.Equal("NOTIFY_NOT_CONFIGURED", await Fails(app, n => n.TestConnectionAsync(new("r1", 0), default)));
        await app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        Assert.Equal("VERSION_CONFLICT", await Fails(app, n => n.SendTestAsync(new("r2", 0), default)));
        Assert.Equal("VALIDATION_FAILED", await Fails(app, n => n.SendTestAsync(new(" ", 1), default)));
        Assert.Empty(app.Ntfy.Requests);
        Assert.Equal("VERSION_CONFLICT,VALIDATION_FAILED", Audit(app, "SendTestNotification"));
    }
}
