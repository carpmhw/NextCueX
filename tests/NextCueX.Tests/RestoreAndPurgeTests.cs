using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NextCueX.Host;
using NextCueX.Infrastructure;

namespace NextCueX.Tests;

public class RestoreAndPurgeTests
{
    const string Secret = "假機密-hunter2-密碼";

    // 判斷檔案的原始位元組是否仍含指定文字，涵蓋已刪除但未覆寫的頁面。
    static bool Contains(string path, string text) =>
        File.ReadAllBytes(path).AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0;

    // 列出資料庫與其附屬檔案。
    static string[] DatabaseFiles(TestApp app) => Directory.GetFiles(Path.GetDirectoryName(app.DatabasePath)!, "nextcuex.db*");

    [Fact]
    public async Task 還原到空目錄_筆數與內容一致且原副本不變()
    {
        using var source = new TestApp();
        source.Admin(["import", "--commit"], File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "samples", "md-001-006.md")));
        await source.SetStatus(1, 1, "Done");
        var backup = new BackupStore(source.Paths, source.Clock).Create("manual");
        source.Stop();
        SqliteConnection.ClearAllPools();
        var original = File.ReadAllBytes(source.DatabasePath);

        using var target = new TestApp();
        target.Stop();
        SqliteConnection.ClearAllPools();
        foreach (var file in DatabaseFiles(target))
            File.Delete(file);
        var (code, output) = target.Admin(["restore", backup.Path]);
        Assert.True(code == 0, output);
        Assert.Contains("待辦 6 筆、歷程 7 筆", output);
        Assert.Equal(original, File.ReadAllBytes(source.DatabasePath));

        target.Restart();
        Assert.Equal("更新 NAS 憑證", (string?)(await target.Task(1))["title"]);
        Assert.Equal("2026-12-26", (string?)(await target.Task(1))["dueDate"]);
        Assert.Equal(2, (await target.Events(1)).Count);
        Assert.Equal(7, await target.Add("還原後新增"));
        Assert.Equal("wal", target.Sql<string>("PRAGMA journal_mode"));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(target.DatabasePath));
    }

    [Fact]
    public async Task 還原撤銷前的備份_列出會恢復的權限_舊登入仍不可使用()
    {
        using var app = TestApp.ForAdmin();
        var admin = new AdminSession(app);
        await admin.Login();
        var viewer = await app.Client("viewer");
        await app.Manage(c => c.SetEnabledAsync(viewer.Id, new("r1", viewer.Version, false), default));
        var backup = new BackupStore(app.Paths, app.Clock).Create("manual");
        await app.Remove("claude");
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.WithToken(TestApp.Claude.Token).GetAsync("/api/tasks")).StatusCode);

        app.Stop();
        SqliteConnection.ClearAllPools();
        var (code, output) = app.Admin(["restore", backup.Path, "--replace"]);
        Assert.True(code == 0, output);
        Assert.Contains("claude　Bearer Token　讀寫　啟用中", output);
        Assert.Contains("viewer　Bearer Token　唯讀　已停用", output);
        Assert.Contains("可能已經恢復", output);
        Assert.DoesNotContain(TestApp.Claude.Token, output);

        app.Restart();
        Assert.Equal(HttpStatusCode.OK, (await app.WithToken(TestApp.Claude.Token).GetAsync("/api/tasks")).StatusCode); // 因此必須提醒
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.Http.GetAsync("/admin/api/clients")).StatusCode);
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM AuditEntries WHERE Action='DisableClient'"));
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM AuditEntries WHERE Action='DeleteClient'"));
    }

    [Fact]
    public void 還原後台功能之前的備份_提醒會重新匯入部署設定()
    {
        using var app = new TestApp();
        app.Stop();
        SqliteConnection.ClearAllPools();
        var old = Path.Combine(app.Paths.Backups, "old.db");
        Directory.CreateDirectory(app.Paths.Backups);
        using (var db = Database.Context(old))
            db.GetService<IMigrator>().Migrate("20261224003855_Reminders");
        SqliteConnection.ClearAllPools();
        var (code, output) = app.Admin(["restore", old, "--replace"]);
        Assert.True(code == 0, output);
        Assert.Contains("重新匯入部署設定", output);
    }

    [Fact]
    public async Task 已有資料時拒絕還原_明確取代時保留舊檔()
    {
        using var app = new TestApp();
        await app.Add("舊資料");
        var backup = new BackupStore(app.Paths, app.Clock).Create("manual");
        await app.Add("備份之後新增");

        Assert.Contains("--replace", app.Admin(["restore", backup.Path]).Output);
        using (app.Hold())
        {
            var (blocked, message) = app.Admin(["restore", backup.Path, "--replace"]);
            Assert.Equal(1, blocked);
            Assert.Contains("停止服務", message);
        }
        await app.Task(2);

        app.Stop();
        SqliteConnection.ClearAllPools();
        var (code, output) = app.Admin(["restore", Path.GetFileName(backup.Path), "--replace"]); // 只給檔名時從備份目錄找
        Assert.True(code == 0, output);
        var kept = Assert.Single(Directory.GetFiles(app.Paths.Replaced, "*.db", SearchOption.AllDirectories));
        Assert.True(Contains(kept, "備份之後新增"));
        app.Restart();
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM Tasks"));
    }

    [Fact]
    public async Task 損壞或較新版本的備份不會取代現有資料()
    {
        using var app = new TestApp();
        await app.Add("現有資料");
        var newer = new BackupStore(app.Paths, app.Clock).Create("manual").Path;
        using (var connection = new SqliteConnection($"Data Source={newer};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO __EFMigrationsHistory VALUES ('29990101000000_Future', '99.0.0')";
            command.ExecuteNonQuery();
        }
        app.Stop();
        SqliteConnection.ClearAllPools();
        Assert.Contains("較新版本", app.Admin(["restore", newer, "--replace"]).Output);
        Assert.Equal(1, app.Admin(["restore", "-", "--replace"], "這不是資料庫").Code);
        Assert.False(Directory.Exists(app.Paths.Replaced));
        app.Restart();
        Assert.Equal("現有資料", (string?)(await app.Task(1))["title"]);
    }

    [Fact]
    public void 舊版程式拒絕開啟較新版本的資料庫()
    {
        using var app = new TestApp();
        app.Execute("INSERT INTO __EFMigrationsHistory VALUES ('29990101000000_Future', '99.0.0')");
        Assert.Contains("較新版本", app.Admin(["import", "--commit"], "- [ ] 甲 | id=MD-1 | status=Todo | created=2026-12-22").Output);
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM Tasks"));
        Assert.Contains("較新版本", Assert.ThrowsAny<Exception>(() => app.Restart()).Message);
    }

    [Fact]
    public async Task 清除須停止服務並輸入相同編號()
    {
        using var app = new TestApp();
        await app.Add("要清除的事項", new { notes = Secret });
        using (app.Hold())
        {
            var (blocked, message) = app.Admin(["purge", "1"], "1\n");
            Assert.Equal(1, blocked);
            Assert.Contains("停止服務", message);
        }

        app.Stop();
        SqliteConnection.ClearAllPools();
        foreach (var answer in new[] { "", "\n", "2\n", "y\n" })
        {
            var (code, output) = app.Admin(["purge", "1"], answer);
            Assert.Equal(1, code);
            Assert.Contains("已取消", output);
            Assert.DoesNotContain(Secret, output);
        }
        Assert.Equal(1, app.Admin(["purge", "99"], "99\n").Code);
        app.Restart();
        Assert.Equal(Secret, (string?)(await app.Task(1))["notes"]);
        Assert.Single(await app.Events(1));
    }

    [Fact]
    public async Task 清除後三處與檔案皆無殘留_並列出仍含舊內容的檔案()
    {
        using var app = new TestApp();
        await app.Add("保留的事項");
        var clean = new BackupStore(app.Paths, app.Clock).Create("manual");
        app.Clock.Now = app.Clock.Now.AddMinutes(1);
        // 長備註會占用獨立頁面，使用者自行移除後，頁面釋出但內容仍留在檔案，須重整才會消失。
        var id = await app.Add("NAS 登入", new { notes = Secret + new string('x', 20000) + "\n" + Secret });
        await app.Patch(id, 1, null, ["notes"]);
        var tainted = new BackupStore(app.Paths, app.Clock).Create("manual");
        var export = Path.Combine(app.Paths.Backups, "export.md");
        File.WriteAllText(export, $"- NAS 登入\n  > {Secret}\n");
        var unrelated = Path.Combine(app.Paths.Backups, "other.md");
        File.WriteAllText(unrelated, "無關內容");
        app.Stop();
        SqliteConnection.ClearAllPools();
        Assert.Contains(DatabaseFiles(app), f => Contains(f, Secret));

        var (code, output) = app.Admin(["purge", $"{id}", export, unrelated], $"{id}\n");
        Assert.True(code == 0, output);
        Assert.All(DatabaseFiles(app), f => Assert.False(Contains(f, Secret), f));
        Assert.All(DatabaseFiles(app), f => Assert.False(Contains(f, "NAS 登入"), f));
        Assert.Contains(Path.GetFileName(tainted.Path), output);
        Assert.DoesNotContain(Path.GetFileName(clean.Path), output);
        Assert.Contains("export.md", output);
        Assert.DoesNotContain("other.md", output);
        Assert.Contains("更換", output);
        Assert.DoesNotContain(Secret, output);

        app.Restart();
        Assert.Equal("保留的事項", (string?)(await app.Task(1))["title"]);
        await app.Get($"/api/tasks/{id}", System.Net.HttpStatusCode.NotFound);
        Assert.Equal(0, app.Sql<int>($"SELECT COUNT(*) FROM TaskEvents WHERE TaskId={id}"));
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM RequestRecords"));
        Assert.Equal(3, await app.Add("新事項不重用編號"));
        Assert.Equal("wal", app.Sql<string>("PRAGMA journal_mode"));
    }

    [Fact]
    public async Task 無法讀取的目錄與中斷的檔案會列為待確認_不影響清除()
    {
        using var app = new TestApp();
        await app.Add("甲", new { project = Secret });
        app.Stop();
        SqliteConnection.ClearAllPools();
        var root = Path.Combine(app.Paths.Backups, "exports");
        var locked = Directory.CreateDirectory(Path.Combine(root, "locked")).FullName;
        File.WriteAllText(Path.Combine(root, "project.md"), Secret);
        File.WriteAllText(Path.Combine(app.Paths.Backups, "nextcuex-20261222T000000Z-daily.db.partial"), "中斷的備份");
        File.WriteAllText(app.DatabasePath + ".restoring", "中斷的還原");
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            var (code, output) = app.Admin(["purge", "1", root], "1\n");
            Assert.True(code == 0, output);
            foreach (var name in new[] { "locked", "project.md", ".partial", ".restoring", "更換" })
                Assert.Contains(name, output);
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Assert.All(DatabaseFiles(app).Where(f => !f.EndsWith(".restoring")), f => Assert.False(Contains(f, Secret), f));
    }

    [Fact]
    public async Task 重整失敗時明確告知_並可再次重整()
    {
        using var app = new TestApp();
        var id = await app.Add("NAS 登入", new { notes = Secret + new string('x', 20000) + "\n" + Secret });
        await app.Patch(id, 1, null, ["notes"]);
        var backup = new BackupStore(app.Paths, app.Clock).Create("manual");
        app.Stop();
        SqliteConnection.ClearAllPools();
        // 使用未註冊定序的索引不影響刪除，但會使 VACUUM 失敗，用來代替磁碟空間不足。
        using (var connection = new SqliteConnection($"Data Source={app.DatabasePath};Pooling=False"))
        {
            connection.Open();
            connection.CreateCollation("missing", string.CompareOrdinal);
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE Broken (V TEXT COLLATE missing); CREATE INDEX IX_Broken ON Broken (V); INSERT INTO Broken VALUES ('a'), ('b')";
            command.ExecuteNonQuery();
        }

        var (code, output) = app.Admin(["purge", $"{id}"], $"{id}\n");
        Assert.Equal(1, code);
        Assert.Contains("尚未重整", output);
        Assert.Contains("compact", output);
        Assert.Contains(Path.GetFileName(backup.Path), output);
        Assert.Contains("更換", output);

        app.Execute("DROP TABLE Broken");
        Assert.Equal(0, app.Admin(["compact"]).Code);
        Assert.All(DatabaseFiles(app), f => Assert.False(Contains(f, Secret), f));
        app.Restart();
        Assert.Equal("wal", app.Sql<string>("PRAGMA journal_mode"));
        await app.Get($"/api/tasks/{id}", System.Net.HttpStatusCode.NotFound);
    }

    [Fact]
    public void 清除匯入的事項會提醒來源檔案()
    {
        using var app = new TestApp();
        app.Admin(["import", "--commit"], $"- [ ] 登入 | id=MD-001 | status=Todo | created=2026-12-22\n  > {Secret}\n");
        app.Stop();
        SqliteConnection.ClearAllPools();
        Assert.Contains("MD-001", app.Admin(["purge", "1"], "1\n").Output);
    }

    [Theory]
    [InlineData("/api/tasks/1", "DELETE")]
    [InlineData("/api/purge", "POST")]
    [InlineData("/api/tasks/1/purge", "POST")]
    public async Task REST_不提供清除(string url, string method)
    {
        using var app = new TestApp();
        await app.Add("甲");
        var response = await app.Http.SendAsync(new(new(method), url));
        Assert.Contains((int)response.StatusCode, new[] { 404, 405 });
        await app.Task(1);
    }

    [Theory]
    [InlineData("purge")]
    [InlineData("purge", "abc")]
    [InlineData("import", "--comit")]
    [InlineData("restore")]
    [InlineData("backup", "多餘")]
    [InlineData("bakcup")]
    public void 參數錯誤時顯示用法且不執行(params string[] args)
    {
        using var app = new TestApp();
        Assert.True(AdminCommands.IsCommand(args));
        var (code, output) = app.Admin(args);
        Assert.Equal(2, code);
        Assert.Contains("用法", output);
    }
}
