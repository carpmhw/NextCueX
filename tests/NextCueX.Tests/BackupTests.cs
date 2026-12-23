using Microsoft.Data.Sqlite;
using NextCueX.Infrastructure;

namespace NextCueX.Tests;

public class BackupTests
{
    const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    // 直接開啟備份檔查詢，不經過任何產品程式。
    static T Read<T>(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (T)Convert.ChangeType(command.ExecuteScalar()!, typeof(T));
    }

    // 等候背景排程完成，避免以固定時間睡眠。
    static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(50);
        Assert.True(condition(), "等候逾時");
    }

    [Fact]
    public async Task 服務運作中備份內容完整且只有擁有者可讀()
    {
        using var app = new TestApp();
        await app.Add("更新 NAS 憑證", new { dueDate = "2026-12-26" });
        var backup = new BackupStore(app.Paths, app.Clock).Create("manual");
        Assert.Equal("更新 NAS 憑證", Read<string>(backup.Path, "SELECT Title FROM Tasks"));
        Assert.Equal(1, Read<int>(backup.Path, "SELECT COUNT(*) FROM TaskEvents"));
        Assert.Equal("ok", Read<string>(backup.Path, "PRAGMA integrity_check"));
        Assert.Equal(OwnerOnly, File.GetUnixFileMode(backup.Path));
        Assert.Equal(OwnerOnly | UnixFileMode.UserExecute, File.GetUnixFileMode(app.Paths.Backups));
        Assert.Equal("nextcuex-20261222T010000Z-manual.db", Path.GetFileName(backup.Path));
    }

    [Fact]
    public async Task 備份失敗不更新最後成功時間也不留下半成品()
    {
        using var app = new TestApp();
        await app.Add("甲");
        var store = new BackupStore(app.Paths, app.Clock);
        store.Create("manual");
        app.Stop();
        var files = Directory.GetFiles(app.Paths.Backups).Order().ToArray();
        SqliteConnection.ClearAllPools();
        app.Clock.Now = app.Clock.Now.AddHours(5);

        // 破壞資料頁但保留檔頭，模擬磁碟損壞。
        using (var file = File.OpenWrite(app.DatabasePath))
        {
            file.Position = 4096;
            file.Write(Enumerable.Repeat((byte)0xFF, (int)file.Length - 4096).ToArray());
        }
        var (code, output) = app.Admin(["backup"]);
        Assert.Equal(1, code);
        Assert.Contains("失敗", output);
        Assert.Equal(new DateTime(2026, 12, 22, 1, 0, 0, DateTimeKind.Utc), store.List()[0].CreatedAtUtc);
        Assert.Equal(files, Directory.GetFiles(app.Paths.Backups).Order());
    }

    [Fact]
    public void 內容不完整的資料庫不會產生備份()
    {
        using var app = new TestApp();
        app.Stop();
        app.Execute("ALTER TABLE TaskEvents RENAME TO Lost");
        var files = Directory.GetFiles(app.Paths.Backups).Order().ToArray();
        app.Clock.Now = app.Clock.Now.AddHours(1);
        Assert.Equal(1, app.Admin(["backup"]).Code);
        Assert.Equal(files, Directory.GetFiles(app.Paths.Backups).Order());
    }

    [Fact]
    public void 完整性檢查會擋下損壞的檔案()
    {
        using var app = new TestApp();
        var path = Path.Combine(app.Paths.Backups, "broken.db");
        Directory.CreateDirectory(app.Paths.Backups);
        app.Execute($"VACUUM INTO '{path}'");
        Database.Verify(path);

        var bytes = File.ReadAllBytes(path);
        Array.Fill(bytes, (byte)0xFF, 4096, 2048);
        File.WriteAllBytes(path, bytes);
        Assert.ThrowsAny<Exception>(() => Database.Verify(path));
    }

    [Fact]
    public void 保留七份每日與四份每週_手動備份不受輪替影響()
    {
        using var app = new TestApp();
        var store = new BackupStore(app.Paths, app.Clock);
        app.Stop();
        Directory.Delete(app.Paths.Backups, recursive: true);
        store.Create("manual");
        for (var day = 0; day < 60; day++)
        {
            store.Create("daily");
            store.Prune();
            app.Clock.Now = app.Clock.Now.AddDays(1);
        }

        // 起點 2026-12-22，最後一天為 2027-02-19（週五）。每週副本為已超出七日範圍的各週最後一份。
        Assert.Equal(
            ["20270219", "20270218", "20270217", "20270216", "20270215", "20270214", "20270213", "20270212", "20270207", "20270131", "20270124"],
            store.List().Where(b => b.Label == "daily").Select(b => b.CreatedAtUtc.ToString("yyyyMMdd")));
        Assert.Single(store.List(), b => b.Label == "manual");
    }

    [Fact]
    public async Task 啟動後自動備份_同一天重啟不重複()
    {
        using var app = new TestApp();
        var store = new BackupStore(app.Paths, app.Clock);
        await WaitFor(() => store.List().Count == 1);
        Assert.Equal("daily", store.List()[0].Label);

        app.Clock.Now = app.Clock.Now.AddHours(14);
        app.Restart();
        await app.Get("/api/status");
        await Task.Delay(300);
        Assert.Single(store.List());

        app.Clock.Now = app.Clock.Now.AddHours(2); // 台北已跨日，UTC 仍為同一天
        app.Restart();
        await WaitFor(() => store.List().Count == 2);
    }

    [Fact]
    public async Task 超過四十八小時未成功備份會在狀態與日誌警告()
    {
        using var app = new TestApp();
        var store = new BackupStore(app.Paths, app.Clock);
        await WaitFor(() => store.List().Count == 1);
        app.Clock.Now = app.Clock.Now.AddHours(49);
        Assert.Equal(["BACKUP_STALE"], store.Warnings()); // 從未送出異機副本代表未啟用，不警告
        app.Clock.Now = app.Clock.Now.AddHours(-49);
        File.WriteAllText(Path.Combine(app.Paths.Backups, BackupStore.CopyMarker), "");
        File.SetLastWriteTimeUtc(Path.Combine(app.Paths.Backups, BackupStore.CopyMarker), app.Clock.Now.UtcDateTime);

        app.Clock.Now = app.Clock.Now.AddHours(48);
        var status = await app.Get("/api/status");
        Assert.Empty(status["warnings"]!.AsArray());
        Assert.Equal("2026-12-22T01:00:00Z", (string?)status["lastBackupAtUtc"]);
        Assert.Equal("2026-12-22T01:00:00Z", (string?)status["lastCopiedAtUtc"]);
        Assert.DoesNotContain(app.Logs.Lines, l => l.Contains("BACKUP_STALE"));

        app.Clock.Now = app.Clock.Now.AddSeconds(1);
        Assert.Equal(["BACKUP_STALE", "BACKUP_COPY_STALE"], (await app.Get("/api/status"))["warnings"]!.AsArray().Select(w => (string)w!));

        // 讓備份目錄無法寫入，確認排程失敗時服務照常運作並留下警告。
        app.Stop();
        File.SetUnixFileMode(app.Paths.Backups, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        app.Restart();
        await WaitFor(() => app.Logs.Lines.Any(l => l.StartsWith("Warning BACKUP_STALE")));
        Assert.Contains(app.Logs.Lines, l => l.StartsWith("Error") && l.Contains("備份失敗"));
        await app.Add("服務仍可寫入");
        File.SetUnixFileMode(app.Paths.Backups, OwnerOnly | UnixFileMode.UserExecute);
    }

    [Fact]
    public async Task 備份目錄無法列出時服務仍可使用()
    {
        using var app = new TestApp();
        await WaitFor(() => new BackupStore(app.Paths, app.Clock).List().Count == 1);
        app.Stop();
        File.SetUnixFileMode(app.Paths.Backups, UnixFileMode.None);
        try
        {
            app.Restart();
            await WaitFor(() => app.Logs.Lines.Any(l => l.StartsWith("Error") && l.Contains("備份失敗")));
            await Task.Delay(200);
            await app.Add("服務仍可寫入");
        }
        finally
        {
            File.SetUnixFileMode(app.Paths.Backups, OwnerOnly | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void 輪替時清掉中斷超過一天的半成品()
    {
        using var app = new TestApp();
        app.Stop();
        string[] files = [Path.Combine(app.Paths.Backups, "old.db.partial"), Path.Combine(app.Paths.Backups, "new.db.partial")];
        foreach (var (file, hours) in files.Zip([-25, -1]))
        {
            File.WriteAllText(file, "");
            File.SetLastWriteTimeUtc(file, app.Clock.Now.UtcDateTime.AddHours(hours));
        }
        new BackupStore(app.Paths, app.Clock).Prune();
        Assert.Equal([false, true], files.Select(File.Exists));
    }

    [Fact]
    public async Task 狀態端點須驗證且唯讀可用()
    {
        using var app = new TestApp();
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await app.WithToken(null).GetAsync("/api/status")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await app.As(TestApp.Viewer).GetAsync("/api/status")).StatusCode);
    }
}
