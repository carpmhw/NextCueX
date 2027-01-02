using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NextCueX.Core;
using NextCueX.Infrastructure;

namespace NextCueX.Tests;

/// <summary>Client 的一次性移轉，以及只能在主機執行的管理員初始化與密碼復原。</summary>
public class ClientSetupTests
{
    const string Password = "測試密碼-correct-horse";
    static readonly TestClient Remote = new("chatgpt-remote", "", Audience: FakeCloudflare.Audience);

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
        db.GetService<IMigrator>().Migrate("20261224003855_Reminders");
    }

    [Fact]
    public async Task 首次啟動匯入各種驗證方式_移除設定後原憑證與權限仍有效()
    {
        var file = Path.GetTempFileName();
        await File.WriteAllTextAsync(file, "token-from-file\n");
        using var app = new TestApp(TestApp.ChatGpt, TestApp.Viewer, new TestClient("file", "token-from-file", TokenFile: file), Remote);
        await app.Add("繳費");
        File.Delete(file);
        app.Settings = [("NextCueX:CloudflareTeam", FakeCloudflare.Team)];
        app.RestartWithoutClients();

        await app.Create("由檔案 token 新增", http: app.WithToken("token-from-file"));
        await app.Create("由登入新增", http: app.ViaCloudflare(app.Cloudflare.Sign()));
        await app.Create("唯讀不可新增", expect: HttpStatusCode.Forbidden, http: app.As(TestApp.Viewer));
        Assert.Equal("chatgpt,file,chatgpt-remote", app.Sql<string>("SELECT group_concat(Client) FROM (SELECT Client FROM TaskEvents ORDER BY Id)"));
        Assert.Equal("chatgpt|Bearer|ReadWrite,viewer|Bearer|ReadOnly,file|Bearer|ReadWrite,chatgpt-remote|Cloudflare|ReadWrite",
            app.Sql<string>("SELECT group_concat(Name || '|' || Auth || '|' || Access) FROM (SELECT * FROM Clients ORDER BY Id)"));
        Assert.Equal(4, app.Sql<int>("SELECT COUNT(*) FROM Clients WHERE BearerCreatedAtUtc IS NULL AND RotatedAtUtc IS NULL AND ExpiresAtUtc IS NULL")); // 匯入時間不等於建立時間
        Assert.Equal("ImportClients|OK", app.Sql<string>("SELECT Action || '|' || Result FROM AuditEntries"));
        app.Stop();
        Assert.DoesNotContain("token-", RawFiles(app));
    }

    [Fact]
    public async Task 任一設定無效時整批不寫也不標記_修正後可重試()
    {
        using var app = new TestApp();
        await app.Add("升級前的資料");
        Downgrade(app);
        var missing = new TestClient("壞掉的設定", "", TokenFile: "/不存在/token");
        var (code, output) = app.Admin(["import-clients"], settings: TestApp.ClientSettings(TestApp.ChatGpt, missing));
        Assert.Equal(1, code);
        Assert.Contains("NextCueX:Clients:1", output);
        Assert.DoesNotContain("token-", output);
        // 設定無效時不升級結構，仍可用舊映像啟動
        Assert.Equal(2, app.Sql<int>("SELECT COUNT(*) FROM __EFMigrationsHistory"));
        Assert.Contains("NextCueX:Clients:1", Assert.ThrowsAny<InvalidOperationException>(() => app.Restart(TestApp.ChatGpt, missing)).Message);

        (code, output) = app.Admin(["import-clients"], settings: TestApp.ClientSettings(TestApp.ChatGpt, TestApp.Viewer));
        Assert.True(code == 0, output);
        Assert.Contains("2 個 Client", output);
        Assert.DoesNotContain("token-", output);
        app.RestartWithoutClients();
        Assert.Equal("升級前的資料", (string?)(await app.Task(1))["title"]);
    }

    [Fact]
    public void 升級既有資料庫前自動備份_重跑不再匯入()
    {
        using var app = new TestApp();
        Downgrade(app);
        Assert.Equal(0, app.Admin(["import-clients"], settings: TestApp.ClientSettings(TestApp.ChatGpt)).Code);
        var backup = Assert.Single(new BackupStore(app.Paths, app.Clock).List(), b => b.Label == "pre-clients");
        using (var connection = Database.Open(backup.Path, SqliteOpenMode.ReadOnly))
            Assert.Null(Database.Execute(connection, "SELECT 1 FROM sqlite_master WHERE name='Clients'"));

        var (code, output) = app.Admin(["import-clients"], settings: TestApp.ClientSettings(TestApp.Claude));
        Assert.Equal(0, code);
        Assert.Contains("先前已完成", output);
        Assert.Equal("chatgpt", app.Sql<string>("SELECT group_concat(Name) FROM Clients"));
    }

    [Fact]
    public async Task 刪除最後一筆後重啟_殘留設定不會恢復存取()
    {
        using var app = new TestApp(TestApp.ChatGpt);
        await app.Remove("chatgpt");
        app.Restart(TestApp.ChatGpt);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.As(TestApp.ChatGpt).GetAsync("/api/tasks")).StatusCode);
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM Clients"));
        Assert.Contains("NextCueX:Clients", app.Logs.Text);
    }

    [Fact]
    public void 未初始化且沒有設定時拒絕啟動()
    {
        var error = TestApp.StartupFailure();
        Assert.Contains("NextCueX:Clients", error.Message);
        Assert.Contains("admin-init", error.Message);
    }

    [Fact]
    public async Task 全新安裝以密碼檔初始化管理員與空名單_沒有_Client_時拒絕一切存取()
    {
        using var app = TestApp.NotStarted();
        var file = Path.Combine(Path.GetDirectoryName(app.DatabasePath)!, "password");
        File.WriteAllText(file, Password + "\n");
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.GroupRead);
        var (code, output) = app.Admin(["admin-init", file]);
        Assert.Equal(1, code);
        Assert.Contains("權限", output);
        Assert.False(File.Exists(app.DatabasePath));

        File.SetUnixFileMode(file, UnixFileMode.UserRead);
        (code, output) = app.Admin(["admin-init", file]);
        Assert.True(code == 0, output);
        Assert.DoesNotContain(Password, output);
        app.RestartWithoutClients();
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.As(TestApp.ChatGpt).GetAsync("/api/tasks")).StatusCode);
        Assert.Equal("admin", app.Sql<string>("SELECT UserName FROM AdminUsers"));
        app.Release();
        Assert.DoesNotContain(Password, RawFiles(app));

        (code, output) = app.Admin(["admin-init", "-"], "another-password");
        Assert.Equal(1, code);
        Assert.Contains("admin-password", output);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1234567\n")]
    public void 密碼過短時不初始化(string password)
    {
        using var app = TestApp.NotStarted();
        var (code, output) = app.Admin(["admin-init", "-"], password);
        Assert.Equal(1, code);
        Assert.Contains("8", output);
        Assert.False(File.Exists(app.DatabasePath));
    }

    [Fact]
    public void 尚有舊設定未匯入時_初始化不會建立空名單()
    {
        using var app = TestApp.NotStarted();
        var (code, output) = app.Admin(["admin-init", "-"], Password, settings: TestApp.ClientSettings(TestApp.ChatGpt));
        Assert.Equal(1, code);
        Assert.Contains("import-clients", output);
        Assert.False(File.Exists(app.DatabasePath));
    }

    [Fact]
    public void 離線復原密碼須停止服務_並更換雜湊與安全戳()
    {
        using var app = new TestApp();
        using (app.Hold())
            Assert.Contains("停止服務", app.Admin(["admin-init", "-"], Password).Output);
        app.Release();
        Assert.Contains("admin-init", app.Admin(["admin-password", "-"], Password).Output);
        Assert.Equal(0, app.Admin(["admin-init", "-"], Password).Code);
        var before = app.Sql<string>("SELECT PasswordHash || SecurityStamp FROM AdminUsers");
        var stamp = app.Sql<string>("SELECT SecurityStamp FROM AdminUsers");

        Assert.Equal(1, app.Admin(["admin-password", "-"], "short").Code);
        Assert.Equal(before, app.Sql<string>("SELECT PasswordHash || SecurityStamp FROM AdminUsers"));
        var (code, output) = app.Admin(["admin-password", "-"], "復原後的新密碼-staple");
        Assert.True(code == 0, output);
        Assert.DoesNotContain("復原後的新密碼-staple", output);
        Assert.DoesNotContain(app.Sql<string>("SELECT PasswordHash FROM AdminUsers"), before);
        Assert.NotEqual(stamp, app.Sql<string>("SELECT SecurityStamp FROM AdminUsers"));
        Assert.Equal("ImportClients,Initialize,ResetPassword", app.Sql<string>("SELECT group_concat(Action) FROM (SELECT Action FROM AuditEntries ORDER BY Id)"));
    }
}
