using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NextCueX.Core;
using NextCueX.Infrastructure;

namespace NextCueX.Tests;

/// <summary>通知設定的一次性移轉、金鑰保護與部署端隔離。</summary>
public class NotificationSetupTests
{
    const string Https = "https://ntfy.example.com";
    static readonly (string Key, string Value)[] Legacy =
        [("NextCueX:Ntfy:Url", "http://ntfy"), ("NextCueX:Ntfy:Topic", "todo"), ("NextCueX:Ntfy:Token", FakeNtfy.Token)];
    static readonly (string Key, string Value) Isolation = ("NextCueX:NotificationIsolation", "true");

    // 收集資料庫、備份與附屬檔案的原始內容，確認沒有明文。
    static string RawFiles(TestApp app)
    {
        SqliteConnection.ClearAllPools();
        return string.Concat(Directory.GetFiles(Path.GetDirectoryName(app.DatabasePath)!, "*.db*", SearchOption.AllDirectories)
            .Select(f => System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(f))));
    }

    // 將已停止的資料庫退回上一版的結構。
    static void Downgrade(TestApp app)
    {
        app.Release();
        using var db = Database.Context(app.DatabasePath);
        db.GetService<IMigrator>().Migrate("20261226165527_ClientAdmin");
    }

    // 新增待辦並設定一小時後的提醒，再將時鐘推進到期。
    static async Task DueReminder(TestApp app)
    {
        var id = await app.Add("備份");
        await app.Send(HttpMethod.Post, "/api/reminders", new { requestId = TestApp.NewId(), taskId = id, remindAt = app.Clock.Now.AddHours(1) }, HttpStatusCode.Created);
        app.Clock.Now = app.Clock.Now.AddHours(1);
    }

    [Fact]
    public async Task 升級時備份並移入資料庫_移除舊設定後沿用原目的地()
    {
        using var app = new TestApp();
        await app.Add("升級前的資料");
        Downgrade(app);
        app.Settings = Legacy;
        app.Restart();
        Assert.Single(Directory.GetFiles(app.Paths.Backups, "*-pre-upgrade.db"));
        app.RestartMigrated();
        await DueReminder(app);
        await app.Dispatch();
        Assert.Equal(["待辦提醒|備份"], app.Ntfy.Messages);
        Assert.Equal(new(1, true, "http://ntfy", "todo", false, true, false, false, false), await app.Notify(n => n.GetAsync(default)));
        Assert.Equal("通知設定|OK", app.Sql<string>("SELECT Target || '|' || Result FROM AuditEntries WHERE Action='ImportNotifications'"));
        app.Stop();
        Assert.DoesNotContain(FakeNtfy.Token, RawFiles(app));
    }

    [Fact]
    public async Task 完成後的舊設定不再覆寫_已停用的不會被重新啟用()
    {
        using var app = TestApp.WithReminders();
        await app.Configure(enabled: false, topic: "changed");
        app.Settings = [("NextCueX:Ntfy:Url", "http://other"), ("NextCueX:Ntfy:Topic", "other"), ("NextCueX:Ntfy:Token", "tk_other")];
        app.Restart();
        var view = await app.Notify(n => n.GetAsync(default));
        Assert.Equal((false, "http://ntfy", "changed", 2), (view.Enabled, view.Url, view.Topic, view.Version));
        Assert.Contains(app.Logs.Lines, l => l.Contains("NextCueX:Ntfy") && l.Contains("請移除"));
        app.Settings = [("NextCueX:Ntfy:Url", "壞掉的內容")]; // 已不再使用，因此也不再檢查
        app.Restart();
    }

    [Fact]
    public async Task 全新安裝預設停用且不需要金鑰()
    {
        using var app = new TestApp();
        Assert.Equal(new(0, false, null, null, false, false, false, false, false), await app.Notify(n => n.GetAsync(default)));
        Assert.False(Directory.Exists(app.KeyPath));
        app.Settings = [("NextCueX:Summary:Daily", "true")]; // 初始化後才開啟摘要，等後台啟用通知時生效
        app.Restart();
    }

    [Fact]
    public async Task 移轉無法完成時不留下設定與標記_排除後可重試()
    {
        using var app = new TestApp();
        Downgrade(app);
        var keys = app.KeyPath;
        void Fails(string expected, params (string, string)[] settings)
        {
            app.Settings = settings;
            var error = Assert.ThrowsAny<Exception>(() => app.Restart());
            Assert.Contains(expected, error.Message);
            Assert.DoesNotContain(FakeNtfy.Token, error.ToString());
            Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='NotificationSetups'"));
        }
        Fails("NextCueX:Ntfy:Topic", Legacy[0], Legacy[2]);
        Fails("NextCueX:Ntfy:Url", Legacy[1], Legacy[2]); // 漏填網址不可默默當成停用
        Fails("移除 NextCueX:Summary", ("NextCueX:Summary:Weekly", "true"));
        File.WriteAllText(keys, "這不是目錄"); // 金鑰無法保存
        Fails("金鑰", Legacy);
        File.Delete(keys);

        // 寫入途中失敗時，設定與標記一起回滾
        app.Settings = [];
        using (var db = Database.Context(app.DatabasePath))
            db.Database.Migrate();
        app.Execute("CREATE TRIGGER fail BEFORE INSERT ON NotificationSetups BEGIN SELECT RAISE(ABORT, 'full'); END");
        app.Settings = Legacy;
        Assert.ThrowsAny<Exception>(() => app.Restart());
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM NotificationSettings"));
        app.Execute("DROP TRIGGER fail");
        app.Restart();
        Assert.True((await app.Notify(n => n.GetAsync(default))).Enabled);
    }

    [Fact]
    public async Task 三項憑證加密保存_金鑰目錄只有擁有者可存取_重建後可使用()
    {
        using var app = new TestApp();
        await app.Configure(true, Https, "todo", "tk_plain", true, "plain-id.access", "plain-secret");
        app.Ntfy.Accepted.Add($"{Https}|Bearer tk_plain");
        app.RestartMigrated();
        await DueReminder(app);
        await app.Dispatch();
        Assert.Equal([$"POST {Https}/|plain-id.access|plain-secret"], app.Ntfy.Requests);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(app.KeyPath));
        app.Admin(["backup"]);
        app.Stop();
        Assert.DoesNotContain("plain", RawFiles(app));
    }

    [Fact]
    public async Task 金鑰遺失_不符或密文損毀時拒絕啟動_不建立新金鑰也不改資料()
    {
        using var app = TestApp.WithReminders();
        await app.Configure(enabled: false); // 停用時同樣要檢查
        app.Release();
        var kept = app.KeyPath + "-kept";
        var before = app.Sql<string>("SELECT Token || Version FROM NotificationSettings");
        void Refuses()
        {
            var error = Assert.ThrowsAny<InvalidOperationException>(() => app.RestartMigrated());
            Assert.Contains("金鑰", error.Message);
            app.Release();
        }
        Directory.Move(app.KeyPath, kept);
        Refuses();
        Assert.False(Directory.Exists(app.KeyPath) && Directory.EnumerateFiles(app.KeyPath).Any());

        new CredentialProtector(app.Paths).Protect("其他", "用途", "產生另一把金鑰");
        Refuses();
        Assert.Equal(before, app.Sql<string>("SELECT Token || Version FROM NotificationSettings"));

        Directory.Delete(app.KeyPath, true);
        Directory.Move(kept, app.KeyPath);
        app.RestartMigrated();
        app.Release();
        app.Execute("UPDATE NotificationSettings SET Token=substr(Token, 1, 40) || 'AAAA' || substr(Token, 45)");
        Refuses();
    }

    [Fact]
    public void 密文不可移到其他欄位或目的地使用()
    {
        using var app = TestApp.NotStarted();
        var protector = new CredentialProtector(app.Paths);
        var text = protector.Protect("Token", Https, "tk_1");
        Assert.Equal("tk_1", new CredentialProtector(app.Paths).Unprotect("Token", Https, text));
        Assert.Throws<TodoException>(() => protector.Unprotect("AccessClientId", Https, text));
        Assert.Throws<TodoException>(() => protector.Unprotect("Token", "https://other.example.com", text));
    }

    [Fact]
    public async Task 金鑰無法保存時不更改原設定()
    {
        using var app = new TestApp();
        File.WriteAllText(app.KeyPath, "這不是目錄");
        var error = await Assert.ThrowsAsync<TodoException>(() => app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token));
        Assert.Equal("NOTIFY_KEY_UNAVAILABLE", error.Code);
        Assert.Equal(0, (await app.Notify(n => n.GetAsync(default))).Version);
        Assert.Equal("NOTIFY_KEY_UNAVAILABLE", app.Sql<string>("SELECT Result FROM AuditEntries WHERE Action='UpdateNotifications'"));
    }

    [Fact]
    public async Task 隔離時無金鑰也可啟動_不外連_不消耗待送_不可修改()
    {
        using var app = TestApp.WithReminders(("NextCueX:Summary:Daily", "true"));
        await DueReminder(app);
        app.Ntfy.Down = true;
        await app.Dispatch(); // 留下一筆等待重試的投遞
        app.Release();
        Directory.Delete(app.KeyPath, true);
        const string State = "SELECT group_concat(Status || Attempts || NextAttemptAtUtc) || (SELECT group_concat(Status) FROM Reminders) || (SELECT Token || Version FROM NotificationSettings) FROM Deliveries";
        var before = app.Sql<string>(State);
        app.Ntfy.Down = false;
        app.Ntfy.Requests.Clear();

        app.Settings = [.. Legacy, ("NextCueX:Summary:Daily", "true"), Isolation];
        app.Restart();
        app.Clock.Now = DateTimeOffset.Parse("2026-12-24T08:00:00+08:00"); // 提醒已逾 24 小時，且在早報時段
        await app.Dispatch();
        var view = await app.Notify(n => n.GetAsync(default));
        Assert.Equal((true, true, "http://ntfy"), (view.Isolated, view.Enabled, view.Url));
        async Task Rejects(Func<NotificationService, Task> action) => Assert.Equal("NOTIFY_ISOLATED",
            (await Assert.ThrowsAsync<TodoException>(() => app.Notify(async n => { await action(n); return 0; }))).Code);
        await Rejects(n => n.UpdateAsync(new("r1", 1, false), default));
        await Rejects(n => n.TestConnectionAsync(new("r2", 1), default));
        await Rejects(n => n.SendTestAsync(new("r3", 1), default));
        Assert.Empty(app.Ntfy.Requests);
        Assert.Equal(before, app.Sql<string>(State));
        Assert.Equal("NOTIFICATION_ISOLATED", (string?)(await app.Get("/api/status"))["warnings"]!.AsArray().Last());
        Assert.Equal("REMINDERS_DISABLED", (string?)(await app.Send(HttpMethod.Post, "/api/reminders",
            new { requestId = "r4", taskId = 1, remindAt = "2027-01-01T08:00:00+08:00" }, HttpStatusCode.Conflict))["code"]);
        Assert.False(Directory.Exists(app.KeyPath));
    }

    [Fact]
    public async Task 隔離時不移轉也不標記_解除後才移入()
    {
        using var app = new TestApp();
        Downgrade(app);
        app.Settings = [.. Legacy, Isolation];
        app.Restart();
        Assert.Single(Directory.GetFiles(app.Paths.Backups, "*-pre-upgrade.db")); // 結構仍會升級，因此同樣先備份
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM NotificationSetups"));
        Assert.Null((await app.Notify(n => n.GetAsync(default))).Url);
        await app.Dispatch();
        app.Settings = Legacy;
        app.Restart();
        Assert.Equal("http://ntfy", (await app.Notify(n => n.GetAsync(default))).Url);
    }

    [Fact]
    public async Task 升級後先執行管理命令時也會先備份()
    {
        using var app = new TestApp();
        await app.Add("升級前的資料");
        Downgrade(app);
        var (code, output) = app.Admin(["admin-init", "-"], TestApp.AdminPassword);
        Assert.True(code == 0, output);
        var backup = Assert.Single(Directory.GetFiles(app.Paths.Backups, "*-pre-upgrade.db"));
        using var db = Database.Context(backup);
        Assert.Equal("20261226165527_ClientAdmin", db.Database.GetAppliedMigrations().Last()); // 舊映像仍可開啟
    }

    [Fact]
    public async Task 金鑰永久遺失時可清除憑證_保留其他資料_重填後恢復送出()
    {
        using var app = new TestApp();
        await app.Configure(true, Https, "todo", FakeNtfy.Token, true, "id.access", "secret");
        await DueReminder(app);
        using (var connection = Database.Open(app.DatabasePath))
        {
            Database.Execute(connection, "SELECT 1 FROM Tasks"); // 代表服務正在使用資料庫
            var (busy, message) = app.Admin(["reset-notifications"]);
            Assert.True(busy == 1 && message.Contains("請先停止服務"), message);
        }
        Assert.Equal(1, (await app.Notify(n => n.GetAsync(default))).Version);
        app.Release();
        Directory.Delete(app.KeyPath, true);
        Assert.Contains("reset-notifications", Assert.ThrowsAny<Exception>(() => app.Restart()).Message);

        app.Release();
        var (code, output) = app.Admin(["reset-notifications"]);
        Assert.True(code == 0, output);
        app.Restart();
        Assert.Equal(new(2, false, Https, "todo", true, false, false, false, false), await app.Notify(n => n.GetAsync(default)));
        Assert.Equal("通知設定|版本 2；停用通知並清除憑證|OK", app.Sql<string>("SELECT Target || '|' || Detail || '|' || Result FROM AuditEntries WHERE Action='ResetNotifications'"));
        async Task Fails(string expected, Func<NotificationService, Task> action) => Assert.Equal(expected,
            (await Assert.ThrowsAsync<TodoException>(() => app.Notify(async n => { await action(n); return 0; }))).Code);
        await Fails("NOTIFY_NOT_CONFIGURED", n => n.TestConnectionAsync(new("r1", 2), default));
        await Fails("NOTIFY_TOKEN_INVALID", n => n.UpdateAsync(new("r2", 2, true), default));
        await Fails("NOTIFY_CLIENT_ID_INVALID", n => n.UpdateAsync(new("r3", 2, true, Token: FakeNtfy.Token), default));
        await app.Dispatch();
        Assert.Empty(app.Ntfy.Requests);

        app.Ntfy.Accepted.Add($"{Https}|Bearer {FakeNtfy.Token}");
        await app.Configure(true, token: FakeNtfy.Token, id: "new.access", secret: "new");
        await app.Dispatch();
        Assert.Equal(["待辦提醒|備份"], app.Ntfy.Messages);
    }

    [Fact]
    public void 尚未移轉或沒有設定時_清除憑證不改資料()
    {
        using var app = new TestApp();
        app.Release();
        var (code, output) = app.Admin(["reset-notifications"]);
        Assert.True(code == 0 && output.Contains("資料未變更"), output);
        Downgrade(app);
        (code, output) = app.Admin(["reset-notifications"]);
        Assert.True(code == 1 && output.Contains("尚未移入"), output);
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM AuditEntries WHERE Action='ResetNotifications'"));
    }

    [Fact]
    public void 隔離的值無法辨識時拒絕啟動()
    {
        using var app = TestApp.NotStarted();
        app.Settings = [("NextCueX:NotificationIsolation", "yes")];
        Assert.ThrowsAny<InvalidOperationException>(() => app.Restart());
    }

    [Fact]
    public async Task 還原時說明通知目的地與待送數量_不顯示憑證()
    {
        using var app = TestApp.WithReminders();
        await DueReminder(app);
        await DueReminder(app);
        await DueReminder(app);
        app.Execute("UPDATE Reminders SET Status='Unknown' WHERE Id > 1");
        app.Execute("INSERT INTO Deliveries (Key, Kind, ReminderId, ScheduledAtUtc, Status, Attempts, NextAttemptAtUtc) VALUES "
            + "('retrying', 'Reminder', 2, '2026-12-22', 'Unknown', 1, '2026-12-22'), ('ended', 'Reminder', 3, '2026-12-22', 'Unknown', 9, NULL)");
        app.Admin(["backup"]);
        var name = Path.GetFileName(Directory.GetFiles(app.Paths.Backups, "*-manual.db").Single());
        app.Release();
        var (code, output) = app.Admin(["restore", name, "--replace"]);
        Assert.True(code == 0, output);
        Assert.Contains("http://ntfy", output);
        Assert.Contains("這份備份沒有摘要排程", output);
        Assert.Contains("待送 2 筆", output); // 結果未知且已停止重試的不會再送出，不計入
        Assert.Contains("NextCueX__NotificationIsolation=true", output);
        Assert.DoesNotContain(FakeNtfy.Token, output);
    }
}
