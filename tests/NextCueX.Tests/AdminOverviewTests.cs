using System.Net;
using System.Text.Json.Nodes;
using NextCueX.Core;
using NextCueX.Infrastructure;

namespace NextCueX.Tests;

/// <summary>後台的系統總覽，經由管理 API 讀取。起始時刻為台北 2026-12-22（週二）09:00。</summary>
public class AdminOverviewTests
{
    /// <summary>每天在同一個整點傳送的摘要，沒有事項時也傳送。</summary>
    static SummaryPlan Every(int hour) => new() { Enabled = true, Days = Enum.GetValues<DayOfWeek>(), Time = new(hour, 0), WeekendTime = new(hour, 0), SkipEmpty = false };

    /// <summary>讀取總覽。推進時鐘後登入會因閒置而失效，因此每次重新登入。</summary>
    static async Task<JsonNode> Read(TestApp app) => await (await AdminSession.SignedIn(app)).Get("/overview");

    static string? Text(JsonNode? node, string name) => (string?)node?[name];

    /// <summary>警告代碼，依回應的順序以逗號連接。</summary>
    static string Warnings(JsonNode overview) => string.Join(',', overview["warnings"]!.AsArray().Select(w => (string?)w));

    /// <summary>各摘要的下次時間，格式為「類型=時間」，到時未排定的加上驚嘆號。</summary>
    static string Summaries(JsonNode overview) => string.Join(' ', overview["notifications"]!["summaries"]!.AsArray()
        .Select(s => $"{s!["kind"]}={Text(s, "nextAtUtc")}{((bool)s["due"]! ? "!" : "")}"));

    static Task Remind(TestApp app, int taskId, string at) =>
        app.Send(HttpMethod.Post, "/api/reminders", new { requestId = TestApp.NewId(), taskId, remindAt = at }, HttpStatusCode.Created);

    /// <summary>將時鐘設到指定時刻並執行一輪排程。</summary>
    static Task At(TestApp app, string time)
    {
        app.Clock.Now = DateTimeOffset.Parse(time);
        return app.Dispatch();
    }

    [Fact]
    public async Task 啟動時間在重啟後更新_觀測時間為讀取當下()
    {
        using var app = TestApp.ForAdmin();
        app.Clock.Now = app.Clock.Now.AddHours(3);
        var overview = await Read(app);
        Assert.Equal(("2026-12-22T01:00:00Z", "2026-12-22T04:00:00Z"), (Text(overview, "startedAtUtc"), Text(overview, "asOfUtc")));
        app.Restart();
        app.Clock.Now = app.Clock.Now.AddMinutes(5);
        overview = await Read(app);
        Assert.Equal(("2026-12-22T04:00:00Z", "2026-12-22T04:05:00Z"), (Text(overview, "startedAtUtc"), Text(overview, "asOfUtc")));
    }

    [Fact]
    public async Task 憑證在三十天前一秒不提示_三十天起即將到期_到期當刻起為過期()
    {
        using var app = TestApp.ForAdmin();
        var expires = app.Clock.Now.AddDays(40);
        app.Certify(expires);
        app.Restart();
        foreach (var (now, expected) in new[]
        {
            (expires.AddDays(-30).AddSeconds(-1), ""), (expires.AddDays(-30), "CERTIFICATE_EXPIRING"),
            (expires.AddSeconds(-1), "CERTIFICATE_EXPIRING"), (expires, "CERTIFICATE_EXPIRED"), (expires.AddDays(1), "CERTIFICATE_EXPIRED"),
        })
        {
            app.Clock.Now = now;
            var overview = await Read(app);
            Assert.Equal((now, expected), (now, string.Join(',', Warnings(overview).Split(',').Where(w => w.StartsWith("CERTIFICATE")))));
            Assert.Equal("2027-01-31T01:00:00Z", Text(overview, "certificateExpiresAtUtc"));
        }
    }

    [Fact]
    public async Task 自動產生的憑證顯示使用中的到期日_檔案更換後未重啟仍為原值()
    {
        using var app = TestApp.ForAdmin();
        app.Settings = [.. app.Settings, ("NextCueX:Admin:CertificateFile", ""), ("NextCueX:Admin:KeyFile", "")];
        app.Restart();
        var file = Path.Combine(app.KeyPath, "admin.pem");
        using var certificate = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(file));
        var expires = $"{certificate.NotAfter.ToUniversalTime():yyyy-MM-ddTHH:mm:ssZ}";
        Assert.Equal(expires, Text(await Read(app), "certificateExpiresAtUtc"));
        File.Delete(file);
        Assert.Equal(expires, Text(await Read(app), "certificateExpiresAtUtc"));
    }

    [Fact]
    public async Task 資料庫筆數與大小與實際儲存的內容相同()
    {
        using var app = TestApp.ForAdmin();
        var database = (await Read(app))["database"]!;
        Assert.Equal((0, 0, 0), ((int)database["tasks"]!, (int)database["events"]!, (int)database["deliveries"]!));

        var id = await app.Add("完成的也計入");
        await app.SetStatus(id, 1, "Done");
        await app.Add("備份");
        for (var i = 0; i < 3; i++)
            app.Execute($"INSERT INTO Deliveries (Key, Kind, ScheduledAtUtc, Status, Attempts) VALUES ('d{i}', 'Daily', '2026-01-0{i + 1}T00:00:00Z', 'Sent', 1)");
        database = (await Read(app))["database"]!;
        Assert.Equal((2, 3, 3), ((int)database["tasks"]!, (int)database["events"]!, (int)database["deliveries"]!));
        Assert.Equal(app.Sql<long>("SELECT COUNT(*) FROM TaskEvents"), (long)database["events"]!);
        Assert.Equal(new FileInfo(app.DatabasePath).Length, (long)database["sizeBytes"]!); // 只計主檔，不含 -wal
    }

    [Fact]
    public async Task 備份份數與最近成功時間_未完成的檔案不計_沒有異機標記時無紀錄()
    {
        using var app = TestApp.ForAdmin();
        var store = await app.BackedUp();
        app.Clock.Now = app.Clock.Now.AddHours(1);
        store.Create("manual");
        File.WriteAllText(Path.Combine(app.Paths.Backups, "nextcuex-20261223T000000Z-daily.db.partial"), "");
        File.WriteAllText(Path.Combine(app.Paths.Backups, "other.db"), "");
        var overview = await Read(app);
        Assert.Equal("""{"count":2,"lastBackupAtUtc":"2026-12-22T02:00:00Z"}""", overview["backup"]!.ToJsonString());
        Assert.Equal("", Warnings(overview));
    }

    [Fact]
    public async Task 備份與異機複製超過四十八小時才警告()
    {
        using var app = TestApp.ForAdmin();
        await app.BackedUp();
        var marker = Path.Combine(app.Paths.Backups, BackupStore.CopyMarker);
        File.WriteAllText(marker, "");
        File.SetLastWriteTimeUtc(marker, app.Clock.Now.UtcDateTime);
        app.Clock.Now = app.Clock.Now.AddHours(48);
        var overview = await Read(app);
        Assert.Equal(("", "2026-12-22T01:00:00Z"), (Warnings(overview), Text(overview["backup"], "lastCopiedAtUtc")));
        app.Clock.Now = app.Clock.Now.AddSeconds(1);
        Assert.Equal("BACKUP_STALE,BACKUP_COPY_STALE", Warnings(await Read(app)));
    }

    [Fact]
    public async Task 沒有任何備份時為零份並警告_目錄不存在時相同()
    {
        using var app = TestApp.ForAdmin();
        await app.BackedUp();
        foreach (var file in Directory.GetFiles(app.Paths.Backups))
            File.Delete(file);
        var overview = await Read(app);
        Assert.Equal(("""{"count":0}""", "BACKUP_STALE"), (overview["backup"]!.ToJsonString(), Warnings(overview)));
        Directory.Delete(app.Paths.Backups);
        overview = await Read(app);
        Assert.Equal(("""{"count":0}""", "BACKUP_STALE"), (overview["backup"]!.ToJsonString(), Warnings(overview)));
    }

    [Theory]
    [InlineData(UnixFileMode.None)]
    [InlineData(UnixFileMode.UserRead)] // 列得出檔名，但無法確認異機標記
    public async Task 備份目錄無法讀取且通知隔離時_只有備份無法取得(UnixFileMode mode)
    {
        using var app = TestApp.ForAdmin();
        await app.BackedUp();
        await app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        await app.Schedule(daily: Every(8));
        app.Settings = [.. app.Settings, ("NextCueX:NotificationIsolation", "true")];
        app.Restart();
        File.SetUnixFileMode(app.Paths.Backups, mode);
        try
        {
            var overview = await Read(app);
            Assert.Null(overview["backup"]);
            Assert.Equal("BACKUP_UNREADABLE,NOTIFICATION_ISOLATED", Warnings(overview)); // 無法確認時不說成逾時
            Assert.Equal((true, true), ((bool)overview["notifications"]!["enabled"]!, (bool)overview["notifications"]!["isolated"]!));
            Assert.Equal("Daily= Weekly= Evening=", Summaries(overview));
            Assert.NotNull(overview["database"]);
            Assert.Contains("無法讀取備份", app.Logs.Text);
        }
        finally
        {
            File.SetUnixFileMode(app.Paths.Backups, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task 統計無法讀取時標明_其他區塊不受影響()
    {
        using var app = TestApp.ForAdmin();
        await app.BackedUp();
        app.Execute("ALTER TABLE DeliveryAttempts RENAME TO Lost");
        var overview = await Read(app);
        Assert.Equal("NOTIFICATION_UNREADABLE", Warnings(overview));
        Assert.Null(overview["notifications"]);
        Assert.Equal((1, 0), ((int)overview["backup"]!["count"]!, (int)overview["database"]!["tasks"]!));
        // 隔離由部署設定決定，統計讀不到時仍須提醒，與 /api/status 一致
        app.Settings = [.. app.Settings, ("NextCueX:NotificationIsolation", "true")];
        app.Restart();
        Assert.Equal("NOTIFICATION_UNREADABLE,NOTIFICATION_ISOLATED", Warnings(await Read(app)));
        app.Settings = [.. app.Settings.Where(s => s.Key != "NextCueX:NotificationIsolation")];
        app.Restart();
        app.Execute("ALTER TABLE Lost RENAME TO DeliveryAttempts");
        app.Execute("ALTER TABLE TaskEvents RENAME TO Lost");
        overview = await Read(app);
        Assert.Equal("DATABASE_UNREADABLE", Warnings(overview));
        Assert.Null(overview["database"]);
        Assert.NotNull(overview["notifications"]);
    }

    [Fact]
    public async Task 停用與沒有紀錄時各時間為空_停用不算異常()
    {
        using var app = TestApp.ForAdmin();
        await app.BackedUp();
        await app.Schedule(evening: Every(21));
        var overview = await Read(app);
        Assert.Equal("""{"enabled":false,"isolated":false,"pendingReminders":0,"failing":0,"summaries":[{"kind":"Daily","enabled":false,"due":false,"periodHandled":false},{"kind":"Weekly","enabled":false,"due":false,"periodHandled":false},{"kind":"Evening","enabled":true,"due":false,"periodHandled":false}]}""",
            overview["notifications"]!.ToJsonString());
        Assert.Equal("", Warnings(overview));
    }

    [Fact]
    public async Task 投遞與下次摘要與各自的頁面一致_失敗與未知分開_讀取不寫入也不連線()
    {
        using var app = TestApp.ForAdmin();
        await app.BackedUp();
        await app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        await app.Schedule(daily: Every(8),
            evening: Every(21));
        await Remind(app, await app.Add("先成功"), "2026-12-22T09:30:00+08:00");
        await Remind(app, await app.Add("三次未成功"), "2026-12-22T10:00:00+08:00");
        await Remind(app, await app.Add("尚未到期"), "2026-12-25T10:00:00+08:00");
        await At(app, "2026-12-22T09:30:00+08:00");
        app.Ntfy.Down = true;
        await At(app, "2026-12-22T10:00:00+08:00");
        (app.Ntfy.Down, app.Ntfy.LoseResponse) = (false, true);
        await At(app, "2026-12-22T10:01:00+08:00");
        Assert.Equal("", Warnings(await Read(app))); // 兩次還不算連續失敗
        (app.Ntfy.Down, app.Ntfy.LoseResponse) = (true, false);
        await At(app, "2026-12-22T10:03:00+08:00");

        var admin = await AdminSession.SignedIn(app);
        await admin.Get("/session");
        string Dump() => string.Join('|', new[] { "Tasks", "TaskEvents", "Deliveries", "DeliveryAttempts", "Reminders", "AuditEntries", "NotificationSettings", "SummarySettings" }
            .Select(table => app.Sql<string>($"SELECT group_concat(Line) FROM (SELECT json_array({app.Sql<string>($"SELECT group_concat(name) FROM pragma_table_info('{table}')")}) AS Line FROM {table})")));
        var (before, requests, backups) = (Dump(), app.Ntfy.Requests.Count, Directory.GetFiles(app.Paths.Backups));
        var overview = await admin.Get("/overview");
        Assert.Equal((before, requests), (Dump(), app.Ntfy.Requests.Count));
        Assert.Equal(backups, Directory.GetFiles(app.Paths.Backups));

        var notifications = overview["notifications"]!;
        Assert.Equal((2, 1), ((int)notifications["pendingReminders"]!, (int)notifications["failing"]!));
        Assert.Equal(("2026-12-22T01:30:00Z", "2026-12-22T02:03:00Z", "2026-12-22T02:01:00Z"),
            (Text(notifications, "lastAcceptedAtUtc"), Text(notifications, "lastFailedAtUtc"), Text(notifications, "lastUnknownAtUtc")));
        Assert.Equal("NOTIFICATION_FAILING", Warnings(overview));
        Assert.Equal("Daily=2026-12-23T00:00:00Z Weekly= Evening=2026-12-22T13:00:00Z", Summaries(overview));
        var stats = await admin.Get("/deliveries/stats");
        foreach (var name in new[] { "pendingReminders", "failing", "lastAcceptedAtUtc", "lastFailedAtUtc", "lastUnknownAtUtc" })
            Assert.Equal(stats[name]!.ToJsonString(), notifications[name]!.ToJsonString());
        Assert.Equal((await admin.Get("/summaries/next"))["items"]!.ToJsonString(), notifications["summaries"]!.ToJsonString());

        // 停用後不再告警，與 /api/status 相同，但仍看得到失敗的筆數
        await app.Configure(enabled: false);
        overview = await Read(app);
        Assert.Equal(("", 1, "Daily= Weekly= Evening="), (Warnings(overview), (int)overview["notifications"]!["failing"]!, Summaries(overview)));
        Assert.Equal("[]", (await app.Get("/api/status"))["warnings"]!.ToJsonString());
    }

    [Fact]
    public async Task 摘要到時尚未排定時標示_排定後改列下一期()
    {
        using var app = TestApp.ForAdmin();
        await app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        app.Clock.Now = DateTimeOffset.Parse("2026-12-23T07:00:00+08:00");
        await app.Schedule(daily: Every(8));
        app.Clock.Now = DateTimeOffset.Parse("2026-12-23T08:00:00+08:00");
        Assert.StartsWith("Daily=2026-12-23T00:00:00Z! ", Summaries(await Read(app)));
        app.Ntfy.Down = true;
        await app.Dispatch();
        var overview = await Read(app);
        Assert.StartsWith("Daily=2026-12-24T00:00:00Z ", Summaries(overview));
        Assert.Equal(0, (int)overview["notifications"]!["pendingReminders"]!); // 等待重試的摘要不算待送提醒
    }

    [Fact]
    public async Task 多項異常依處理順序列出()
    {
        using var app = TestApp.ForAdmin();
        await app.BackedUp();
        await app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        await Remind(app, await app.Add("備份"), "2026-12-25T10:00:00+08:00");
        app.Certify(DateTimeOffset.Parse("2026-12-25T10:03:00+08:00").AddDays(30));
        app.Restart();
        app.Ntfy.Down = true;
        foreach (var time in new[] { "10:00", "10:01", "10:03" })
            await At(app, $"2026-12-25T{time}:00+08:00");
        Assert.Equal("BACKUP_STALE,NOTIFICATION_FAILING,CERTIFICATE_EXPIRING", Warnings(await Read(app)));
    }
}
