using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NextCueX.Core;

namespace NextCueX.Infrastructure;

/// <summary>須停止服務才能執行的還原與永久清除。只供主機命令使用，不可由 REST 或 MCP 呼叫。</summary>
public static class Maintenance
{
    // 還原備份。先在旁邊驗證完整，再換上；被換下的舊檔移到 replaced 目錄，不刪除也不覆寫。
    public static (int Tasks, int Events) Restore(StoragePaths paths, Stream source, bool replace, DateTime nowUtc)
    {
        string[] current = [.. new[] { "", "-wal", "-shm" }.Select(suffix => paths.Database + suffix).Where(File.Exists)];
        if (current.Length > 0 && !replace)
            throw new InvalidOperationException("目的地已有資料庫。確定要換下它時，請停止服務並加上 --replace，舊檔會保留。");

        Database.CreatePrivateDirectory(Path.GetDirectoryName(paths.Database)!);
        var incoming = paths.Database + ".restoring";
        try
        {
            using (var file = Database.CreatePrivate(incoming))
            {
                source.CopyTo(file);
                file.Flush(flushToDisk: true);
            }
            var counts = Database.Verify(incoming);
            using (var db = Database.Context(incoming))
                Database.RejectNewer(db);
            if (current.Length > 0)
            {
                ReleaseCurrent(paths.Database);
                var kept = Path.Combine(paths.Replaced, nowUtc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture));
                Database.CreatePrivateDirectory(kept);
                foreach (var file in current.Where(File.Exists))
                    File.Move(file, Path.Combine(kept, Path.GetFileName(file)));
            }
            File.Move(incoming, paths.Database);
            return counts;
        }
        finally
        {
            File.Delete(incoming);
        }
    }

    // 確認沒有其他程序使用現有資料庫。檔案已損壞時仍須能還原，因此只擋下使用中的情況。
    static void ReleaseCurrent(string path)
    {
        try
        {
            using var connection = Database.Open(path);
            Database.RequireExclusive(connection);
        }
        catch (SqliteException)
        {
            // 無法開啟的損壞檔案沒有服務能使用，原樣移走供日後檢查。
        }
    }

    // 取得清除前要給管理者確認的標題，找不到時回傳 null。
    public static string? FindTitle(StoragePaths paths, int id)
    {
        using var connection = Database.Open(paths.Database, SqliteOpenMode.ReadWrite);
        return (string?)Database.Execute(connection, "SELECT Title FROM Tasks WHERE Id=$id", ("$id", id));
    }

    // 永久清除待辦、歷程、提醒與請求紀錄並重整檔案。回傳來源編號、仍可能含舊內容的檔案，以及重整是否成功。
    // 先找出其他檔案再刪除：刪除後就沒有可供比對的內容，中途失敗會讓使用者拿不到清單。
    public static (string? SourceId, IReadOnlyList<string> Remaining, bool Compacted) Purge(StoragePaths paths, int id, IEnumerable<string> otherPaths)
    {
        using var connection = Database.Open(paths.Database);
        Database.RequireExclusive(connection);
        var createdAt = Database.Execute(connection, "SELECT CreatedAtUtc FROM Tasks WHERE Id=$id", ("$id", id))!;
        var sourceId = Database.Execute(connection, "SELECT SourceId FROM Tasks WHERE Id=$id", ("$id", id)) as string;
        var contents = ReadContents(connection, id);
        string[] remaining =
        [
            .. new[] { paths.Backups, paths.Replaced, paths.Database + ".restoring" }.Where(Path.Exists).SelectMany(ListFiles)
                .Where(path => Path.GetExtension(path) is ".db" or ".partial" or ".restoring" && HasTask(path, id, createdAt)),
            .. otherPaths.SelectMany(ListFiles).Where(path => MayContain(path, sourceId, contents)),
        ];

        Database.Execute(connection, "PRAGMA secure_delete=ON");
        using (var transaction = connection.BeginTransaction())
        {
            foreach (var sql in new[]
            {
                "DELETE FROM RequestRecords WHERE json_extract(ResponseJson, '$.task.id')=$id OR json_extract(ResponseJson, '$.reminder.taskId')=$id",
                "DELETE FROM DeliveryAttempts WHERE DeliveryId IN (SELECT Id FROM Deliveries WHERE ReminderId IN (SELECT Id FROM Reminders WHERE TaskId=$id))",
                "DELETE FROM Deliveries WHERE ReminderId IN (SELECT Id FROM Reminders WHERE TaskId=$id)",
                "DELETE FROM Reminders WHERE TaskId=$id",
                "DELETE FROM TaskEvents WHERE TaskId=$id",
                "DELETE FROM Tasks WHERE Id=$id",
            })
            {
                Database.Execute(connection, sql, ("$id", id));
            }
            transaction.Commit();
        }
        try
        {
            Database.Execute(connection, "VACUUM");
            return (sourceId, remaining, true);
        }
        catch (SqliteException)
        {
            return (sourceId, remaining, false); // 已刪除而無法復原，須讓呼叫端告知仍有殘留，而不是回報整體失敗
        }
    }

    // 重整資料庫，清掉先前刪除或修改後殘留在檔案中的內容。
    public static void Compact(StoragePaths paths)
    {
        using var connection = Database.Open(paths.Database);
        Database.RequireExclusive(connection);
        Database.Execute(connection, "VACUUM");
    }

    // 列出路徑下所有檔案。無法進入的目錄與目錄連結以自身代表，後續讀取會失敗而列為待確認，不會默默略過。
    static IEnumerable<string> ListFiles(string path)
    {
        if (!Directory.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            return [path];
        try
        {
            return Directory.GetFileSystemEntries(path).SelectMany(ListFiles);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [path];
        }
    }

    // 收集此事項曾出現過的文字，包含已被修改掉的舊內容。機密可能誤填在任何文字欄位。
    static HashSet<string> ReadContents(SqliteConnection connection, int id)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ChangesJson FROM TaskEvents WHERE TaskId=$id";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        var contents = new HashSet<string>();
        while (reader.Read())
        {
            var changes = JsonSerializer.Deserialize<Dictionary<string, FieldChange>>(reader.GetString(0), TodoJson.Options)!;
            foreach (var (_, change) in changes.Where(c => c.Key is "title" or "notes" or "project" or "dateHint" or "remindHint"))
            {
                // 備註在 Markdown 中逐行縮排，因此以行比對。單一字元幾乎必定誤判，不列入。
                contents.UnionWith($"{change.From}\n{change.To}".Split('\n', StringSplitOptions.TrimEntries).Where(line => line.Length > 1));
            }
        }
        return contents;
    }

    // 判斷備份是否含同一筆事項。同時比對建立時間，避免還原後重複使用的編號造成誤判。
    static bool HasTask(string path, int id, object createdAt)
    {
        try
        {
            using var connection = Database.Open(path, SqliteOpenMode.ReadOnly);
            return Database.Execute(connection, "SELECT 1 FROM Tasks WHERE Id=$id AND CreatedAtUtc=$created", ("$id", id), ("$created", createdAt)) is not null;
        }
        catch (SqliteException)
        {
            return true; // 無法判讀的檔案寧可列出，由使用者決定
        }
    }

    // 以文字比對匯出檔或其他檔案，寧可多列也不遺漏。
    static bool MayContain(string path, string? sourceId, HashSet<string> contents)
    {
        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            return contents.Any(text.Contains) || contents.Any(line => text.Contains(line.Replace("|", @"\|")))
                || (sourceId is not null && text.Contains($"id={sourceId}"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return true; // 無法讀取時同樣列出
        }
    }
}
