using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace NextCueX.Infrastructure;

/// <summary>資料庫檔案與備份目錄的位置。服務與主機工具共用，避免兩邊指向不同檔案。</summary>
public sealed record StoragePaths(string Database, string Backups)
{
    /// <summary>還原時被換下的舊資料庫。與資料庫同一磁碟，移動時不需複製。</summary>
    public string Replaced => Path.Combine(Path.GetDirectoryName(Database)!, "replaced");

    /// <summary>通知憑證的金鑰。部署時另外指定到獨立的資料卷，單獨取得資料庫或備份時才無法解密。</summary>
    public string Keys { get; init; } = Path.Combine(Path.GetDirectoryName(Database)!, "keys");
}

/// <summary>直接操作資料庫檔案的共用動作，供備份、還原與清除使用。</summary>
public static class Database
{
    // 開啟獨立連線。不使用連線池，命令結束後檔案立即釋放，才能移動或重整。
    public static SqliteConnection Open(string path, SqliteOpenMode mode = SqliteOpenMode.ReadWrite)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    // 執行單一敘述並回傳第一個值。
    public static object? Execute(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command.ExecuteScalar();
    }

    // 逐頁檢查檔案，並確認是本服務的資料庫。回傳筆數供人工核對。
    public static (int Tasks, int Events) Verify(string path)
    {
        using var connection = Open(path, SqliteOpenMode.ReadOnly);
        if (Execute(connection, "PRAGMA integrity_check") is not "ok")
            throw new InvalidDataException("資料庫完整性檢查未通過。");
        return (Convert.ToInt32(Execute(connection, "SELECT COUNT(*) FROM Tasks")),
            Convert.ToInt32(Execute(connection, "SELECT COUNT(*) FROM TaskEvents")));
    }

    // 建立供主機工具使用的 DbContext。
    public static NextCueXDbContext Context(string path) =>
        new(new DbContextOptionsBuilder<NextCueXDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()).Options);

    // 擋下由較新版本升級過的資料庫。EF 會忽略不認得的遷移，舊程式照常寫入可能弄壞資料。
    public static void RejectNewer(NextCueXDbContext db)
    {
        if (db.Database.GetAppliedMigrations().Except(db.Database.GetMigrations()).Any())
            throw new InvalidDataException("資料庫來自較新版本的程式。請使用相同或更新的版本，或還原升級前的備份。");
    }

    // 離開 WAL 模式需要獨占檔案，因此可用來確認沒有其他連線，同時將 WAL 內容併回主檔。
    // 閒置的服務可能沒有開啟連線而通過檢查，所以主機腳本仍會先停止服務，這裡是最後一道防線。
    public static void RequireExclusive(SqliteConnection connection)
    {
        connection.DefaultTimeout = 1;
        object? mode = null;
        try
        {
            mode = Execute(connection, "PRAGMA journal_mode=DELETE"); // 無法切換時可能回傳原模式，也可能拋出例外
        }
        catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6) // SQLITE_BUSY、SQLITE_LOCKED
        {
        }
        if (mode is not "delete")
            throw new InvalidOperationException("資料庫使用中，請先停止服務。");
    }

    // 建立只有擁有者可讀寫的空檔案。
    public static FileStream CreatePrivate(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    // 建立只有擁有者可進入的目錄。已存在的目錄不改變權限。
    public static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path);
        else
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
