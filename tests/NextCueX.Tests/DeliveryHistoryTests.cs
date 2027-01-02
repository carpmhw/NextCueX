using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NextCueX.Infrastructure;

namespace NextCueX.Tests;

/// <summary>每次嘗試的紀錄。直接核對資料庫，因為一般的 API 不提供這些內容。</summary>
public class DeliveryHistoryTests
{
    const string Tomorrow8 = "2026-12-23T08:00:00+08:00";

    static Task<JsonNode> Remind(TestApp app, int taskId, string at = Tomorrow8) =>
        app.Send(HttpMethod.Post, "/api/reminders", new { requestId = TestApp.NewId(), taskId, remindAt = at }, HttpStatusCode.Created);

    /// <summary>將時鐘設到指定時刻並執行一輪排程。</summary>
    static Task At(TestApp app, string time)
    {
        app.Clock.Now = DateTimeOffset.Parse(time);
        return app.Dispatch();
    }

    /// <summary>所有嘗試，格式為「投遞-次序 結果 分類 開始&gt;結束」，時間為 UTC 的時分秒，沒有值時為 -。</summary>
    static string[] Attempts(TestApp app) => app.Sql<string>("""
        SELECT group_concat(Line, ';') FROM (SELECT DeliveryId || '-' || Number || ' ' || Outcome || ' ' || ifnull(Failure, '-') || ' '
            || substr(StartedAtUtc, 12, 8) || '>' || ifnull(substr(SettledAtUtc, 12, 8), '-') AS Line FROM DeliveryAttempts ORDER BY Id)
        """).Split(';', StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public async Task 每次嘗試各留一筆_重試與恢復都不覆寫先前的結果()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        app.Ntfy.Down = true;
        await At(app, Tomorrow8);
        (app.Ntfy.Down, app.Ntfy.Status) = (false, HttpStatusCode.TooManyRequests);
        await At(app, "2026-12-23T08:01:00+08:00");
        app.Ntfy.Status = HttpStatusCode.OK;
        app.Restart();
        await At(app, "2026-12-23T08:03:00+08:00");
        Assert.Equal(["1-1 NotSent Connection 00:00:00>00:00:00", "1-2 NotSent RateLimited 00:01:00>00:01:00", "1-3 Sent - 00:03:00>00:03:00"], Attempts(app));
        Assert.Equal(["reminder-1-v1", "reminder-1-v1"], app.Ntfy.Keys);
    }

    [Theory]
    [InlineData(401, "NotSent Rejected")]
    [InlineData(403, "NotSent Rejected")]
    [InlineData(429, "NotSent RateLimited")]
    [InlineData(302, "NotSent Upstream")]
    [InlineData(500, "NotSent Upstream")]
    [InlineData(504, "Unknown Upstream")]
    public async Task 錯誤回應依狀態碼分類_不推斷由誰拒絕(int status, string expected)
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        app.Ntfy.Status = (HttpStatusCode)status;
        await At(app, Tomorrow8);
        Assert.StartsWith($"1-1 {expected} ", Attempts(app).Single());
    }

    [Theory]
    [InlineData("<html>登入</html>")]
    [InlineData(null)] // 超過讀取上限
    public async Task 回應不是_ntfy_的訊息時為原因不明(string? body)
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        app.Ntfy.Body = body ?? new string(' ', 100_000);
        await At(app, Tomorrow8);
        Assert.StartsWith("1-1 Unknown Unclear ", Attempts(app).Single());
    }

    [Fact]
    public async Task 逾時後遭拒並停止重試_兩次結果各自保留_整筆仍為未知()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        var arrived = new TaskCompletionSource();
        app.Ntfy.Hang = true;
        app.Ntfy.During = () => { arrived.SetResult(); return Task.CompletedTask; };
        var run = At(app, Tomorrow8);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["1-1 Unknown - 00:00:00>-"], Attempts(app)); // 送出期間還沒有結果
        app.Clock.Now = DateTimeOffset.Parse("2026-12-23T08:00:15+08:00");
        app.Clock.Fire(NtfyNotifier.Timeout);
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        (app.Ntfy.Hang, app.Ntfy.During, app.Ntfy.Status) = (false, null, HttpStatusCode.Forbidden);
        await At(app, "2026-12-23T08:01:00+08:00");
        app.Ntfy.Status = HttpStatusCode.OK;
        await At(app, "2026-12-24T08:00:01+08:00"); // 超過 24 小時，停止而不再嘗試
        Assert.Equal(["1-1 Unknown Timeout 00:00:00>00:00:15", "1-2 NotSent Rejected 00:01:00>00:01:00"], Attempts(app));
        Assert.Equal("Unknown|2|", app.Sql<string>("SELECT Status || '|' || Attempts || '|' || ifnull(NextAttemptAtUtc, '') FROM Deliveries"));
    }

    [Fact]
    public async Task 送出途中中斷時保留沒有結束時間的紀錄_重啟後另記一次()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        app.Ntfy.During = () => throw new InvalidOperationException("模擬程式終止");
        await Assert.ThrowsAsync<InvalidOperationException>(() => At(app, Tomorrow8));
        app.Ntfy.During = null;
        app.Restart();
        await At(app, "2026-12-23T08:01:00+08:00");
        Assert.Equal(["1-1 Unknown - 00:00:00>-", "1-2 Sent - 00:01:00>00:01:00"], Attempts(app));
    }

    [Fact]
    public async Task 略過而未送出的投遞沒有嘗試紀錄()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        app.Ntfy.Down = true;
        await At(app, Tomorrow8);
        await At(app, "2026-12-24T08:00:01+08:00"); // 改列入漏送通知，原本的投遞停止
        Assert.Equal(["1-1", "2-1"], Attempts(app).Select(a => a.Split(' ')[0]));
        Assert.Equal("Stopped", app.Sql<string>("SELECT Status FROM Deliveries WHERE Id=1"));
    }

    [Fact]
    public async Task 歷程不含標題_目的地_憑證與原始錯誤()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("機密標題"));
        (app.Ntfy.Status, app.Ntfy.Body) = (HttpStatusCode.Forbidden, "機密回應");
        await At(app, Tomorrow8);
        Assert.Equal("Id,DeliveryId,Number,StartedAtUtc,SettledAtUtc,Outcome,Failure",
            app.Sql<string>("SELECT group_concat(name) FROM pragma_table_info('DeliveryAttempts')"));
        Assert.Equal(["1-1 NotSent Rejected 00:00:00>00:00:00"], Attempts(app));
        Assert.DoesNotContain(app.Logs.Lines.Where(l => !l.StartsWith("Trace ") && !l.StartsWith("Debug ")), l => l.Contains("機密") || l.Contains(FakeNtfy.Token));
    }

    [Fact]
    public async Task 由上一版升級_投遞與鍵不變_舊的嘗試不補造_之後接續次序()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        app.Ntfy.Down = true;
        await At(app, Tomorrow8);
        await At(app, "2026-12-23T08:01:00+08:00");
        app.Release();
        await using (var db = Database.Context(app.DatabasePath))
            await db.GetService<IMigrator>().MigrateAsync("20261226182755_NotificationSettings");
        const string columns = "SELECT Key || Kind || ReminderId || ReminderVersion || ScheduledAtUtc || Status || Attempts || LastAttemptAtUtc || NextAttemptAtUtc || LastError FROM Deliveries";
        var before = app.Sql<string>(columns);

        app.Restart();
        Assert.Equal(before, app.Sql<string>(columns));
        Assert.Empty(Attempts(app));
        await At(app, "2026-12-23T08:03:00+08:00");
        Assert.Equal(["1-3 NotSent Connection 00:03:00>00:03:00"], Attempts(app));
    }

    [Fact]
    public async Task 永久清除會一併刪除該筆的嘗試_其他不受影響()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("機密標題"));
        await Remind(app, await app.Add("保留"));
        await At(app, Tomorrow8);
        Assert.Equal(2, Attempts(app).Length);
        app.Release();
        var (code, output) = app.Admin(["purge", "1"], "1\n");
        Assert.True(code == 0, output);
        Assert.Equal(["2-1"], Attempts(app).Select(a => a.Split(' ')[0]));
        Assert.Throws<SqliteException>(() => app.Execute("DELETE FROM Deliveries")); // 不可留下沒有投遞的嘗試
    }
}
