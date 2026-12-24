using Microsoft.Data.Sqlite;

namespace NextCueX.Tests;

public class SchemaTests
{
    [Fact]
    public void 空資料庫啟動後建立所有資料表()
    {
        using var app = new TestApp();
        Assert.Equal("Deliveries,Reminders,RequestRecords,TaskEvents,Tasks", app.Sql<string>(
            "SELECT group_concat(name) FROM (SELECT name FROM sqlite_master WHERE type='table' AND name IN ('Tasks','TaskEvents','RequestRecords','Reminders','Deliveries') ORDER BY name)"));
        Assert.Equal(2, app.Sql<int>("SELECT COUNT(*) FROM __EFMigrationsHistory"));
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
}
