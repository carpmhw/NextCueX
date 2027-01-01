using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NextCueX.Infrastructure;

namespace NextCueX.Tests;

public class SchemaTests
{
    [Fact]
    public void 空資料庫啟動後建立所有資料表()
    {
        using var app = new TestApp();
        Assert.Equal("AdminRequests,AdminUsers,AuditEntries,ClientSetups,Clients,Deliveries,DeliveryAttempts,NotificationSettings,NotificationSetups,Reminders,RequestRecords,SummarySettings,TaskEvents,Tasks", app.Sql<string>(
            "SELECT group_concat(name) FROM (SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE '\\_\\_EF%' ESCAPE '\\' ORDER BY name)"));
        Assert.Equal(6, app.Sql<int>("SELECT COUNT(*) FROM __EFMigrationsHistory"));
        Assert.Equal(1, app.Sql<int>("SELECT \"notnull\" FROM pragma_table_info('TaskEvents') WHERE name='Client'"));
    }

    [Fact]
    public async Task 非空_sourceId_唯一_空值可重複()
    {
        using var app = new TestApp();
        await app.Add("甲");
        await app.Add("乙");
        app.Sql<string>("UPDATE Tasks SET SourceId='MD-001' WHERE Id=1");
        var error = Assert.Throws<SqliteException>(() => app.Sql<string>("UPDATE Tasks SET SourceId='MD-001' WHERE Id=2"));
        Assert.Contains("UNIQUE", error.Message);
        Assert.Equal("MD-001", (string?)(await app.Task(1))["sourceId"]);
    }

    [Fact]
    public void Client_名稱_雜湊與_AUD_在資料庫也不可重複_空值可重複()
    {
        using var app = new TestApp();
        app.Execute("UPDATE Clients SET Audience='aud-1' WHERE Id=1");
        foreach (var column in new[] { "NameKey", "TokenHash", "Audience" })
        {
            var error = Assert.Throws<SqliteException>(() => app.Execute($"UPDATE Clients SET {column}=(SELECT {column} FROM Clients WHERE Id=1) WHERE Id=2"));
            Assert.Contains($"UNIQUE constraint failed: Clients.{column}", error.Message);
        }
        app.Execute("UPDATE Clients SET Audience=NULL, TokenHash=NULL");
    }

    [Fact]
    public async Task 由上一版資料庫升級後_歷程原名與請求紀錄不變_原請求仍可重送()
    {
        using var app = new TestApp();
        var first = await app.Create("繳費", new { dueDate = "2026-12-26" }, requestId: "r1");
        app.Stop();
        SqliteConnection.ClearAllPools();
        // 退回上一版的結構，只留下當時就存在的資料表。
        await using (var db = Database.Context(app.DatabasePath))
            await db.GetService<IMigrator>().MigrateAsync("20261224003855_Reminders");
        app.Execute("UPDATE TaskEvents SET Client='已移除的 Client'");
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='Clients'"));
        var record = app.Sql<string>("SELECT RequestId || ContentHash || ResponseJson || CreatedAtUtc FROM RequestRecords");

        app.Restart();
        Assert.Equal(6, app.Sql<int>("SELECT COUNT(*) FROM __EFMigrationsHistory"));
        Assert.Equal(record, app.Sql<string>("SELECT RequestId || ContentHash || ResponseJson || CreatedAtUtc FROM RequestRecords"));
        Assert.Equal("已移除的 Client", (string?)(await app.Events(1))[0]!["client"]);
        var again = await app.Create("繳費", new { dueDate = "2026-12-26" }, requestId: "r1");
        Assert.Equal(first.ToJsonString(), again.ToJsonString());
    }
}
