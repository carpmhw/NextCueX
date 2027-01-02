using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using NextCueX.Core;

namespace NextCueX.Infrastructure;

public sealed record BackupFile(string Path, DateTime CreatedAtUtc, string Label);

/// <summary>已完成的備份份數與最近時間。時間為 null 代表沒有紀錄，LastCopiedAtUtc 為 null 也可能是未啟用異機備份。</summary>
public sealed record BackupReport(int Count, DateTime? LastBackupAtUtc, DateTime? LastCopiedAtUtc);

/// <summary>
/// 備份檔的建立、列出與輪替。最後成功時間直接取自檔名，不另外記錄：
/// 只有通過檢查的檔案才會取得正式檔名，因此失敗時不會被誤認為成功。
/// </summary>
public sealed partial class BackupStore(StoragePaths paths, TimeProvider clock)
{
    public const string Daily = "daily";

    /// <summary>由 scripts/copy-backups.sh 在副本送達另一台裝置後更新，修改時間即最後成功時間。不存在代表未啟用異機備份。</summary>
    public const string CopyMarker = ".copied";

    // 產生一致性備份。VACUUM INTO 可在服務寫入時執行，且不會帶入已刪除內容的殘留。
    public BackupFile Create(string label)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        Database.CreatePrivateDirectory(paths.Backups);
        var target = Path.Combine(paths.Backups, $"nextcuex-{now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}-{label}.db");
        var partial = target + ".partial";
        try
        {
            Database.CreatePrivate(partial).Dispose(); // 先以受限權限建立，SQLite 會寫入既有的空檔案
            using (var connection = Database.Open(paths.Database))
                Database.Execute(connection, "VACUUM INTO $path", ("$path", partial));
            Database.Verify(partial);
            using (var file = new FileStream(partial, FileMode.Open, FileAccess.ReadWrite))
                file.Flush(flushToDisk: true);
            File.Move(partial, target, overwrite: true);
        }
        finally
        {
            File.Delete(partial);
        }
        return new(target, now, label);
    }

    // 套用尚未執行的遷移。已有資料時先備份，因為升級後舊映像無法再開啟。所有會升級結構的入口都須經過這裡。
    public void Upgrade(NextCueXDbContext db)
    {
        Database.RejectNewer(db);
        if (db.Database.GetPendingMigrations().Any() && db.Database.GetAppliedMigrations().Any())
            Create("pre-upgrade");
        db.Database.Migrate();
    }

    // 由新到舊列出備份。
    public IReadOnlyList<BackupFile> List() => Parse(FindFiles("*.db"));

    // 讀取備份狀態。與 List 不同，目錄無法讀取時會拋出，讓總覽能與「沒有備份」分開。
    public BackupReport Inspect()
    {
        string[] files;
        try
        {
            files = Directory.GetFiles(paths.Backups, "*.db");
        }
        catch (DirectoryNotFoundException)
        {
            files = []; // 尚未建立過備份
        }
        var copied = File.GetLastWriteTimeUtc(Path.Combine(paths.Backups, CopyMarker)); // 不存在時為 1601 年。File.Exists 會把沒有權限也當成不存在
        var backups = Parse(files);
        return new(backups.Count, backups.FirstOrDefault()?.CreatedAtUtc, copied.Year > 1601 ? copied : null);
    }

    // 由檔名取得建立時間，略過不是備份的檔案，由新到舊排列。
    static IReadOnlyList<BackupFile> Parse(string[] files) =>
        [.. files
            .Select(path => (path, match: NamePattern().Match(Path.GetFileName(path))))
            .Where(f => f.match.Success)
            .Select(f => new BackupFile(f.path, DateTime.ParseExact(f.match.Groups[1].Value, "yyyyMMdd'T'HHmmss'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal), f.match.Groups[2].Value))
            .OrderByDescending(b => b.CreatedAtUtc)];

    // 今天（服務時區）是否已有每日備份。
    public bool HasDailyFor(DateOnly today) => List().Any(b => b.Label == Daily && LocalDay(b) == today);

    // 保留最近七份每日備份，並從更早的備份中保留最近四週各一份。手動與匯入前的備份由使用者自行刪除。
    public void Prune()
    {
        var daily = List().Where(b => b.Label == Daily).ToArray();
        var weekly = daily.Skip(7)
            .GroupBy(b => (ISOWeek.GetYear(LocalDay(b).ToDateTime(default)), ISOWeek.GetWeekOfYear(LocalDay(b).ToDateTime(default))))
            .Take(4).Select(week => week.First());
        foreach (var backup in daily.Skip(7).Except(weekly.ToArray()))
            File.Delete(backup.Path);

        // 程序在備份途中被終止時會留下半成品。只清理一天以前的，避免刪到正在進行的手動備份。
        foreach (var partial in FindFiles("*.partial").Where(f => File.GetLastWriteTimeUtc(f) < clock.GetUtcNow().UtcDateTime.AddDays(-1)))
            File.Delete(partial);
    }

    // 列出備份目錄的檔案。目錄不存在或無法讀取時視為沒有可用的備份，由警告提醒，不讓狀態查詢失敗。
    string[] FindFiles(string pattern)
    {
        try
        {
            return Directory.GetFiles(paths.Backups, pattern);
        }
        catch (Exception error) when (error is DirectoryNotFoundException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // 最後一次成功備份，以及最後一次送達另一台裝置的時間。
    public (DateTime? BackupAtUtc, DateTime? CopiedAtUtc) LastSuccess()
    {
        var marker = Path.Combine(paths.Backups, CopyMarker);
        return (List().FirstOrDefault()?.CreatedAtUtc, File.Exists(marker) ? File.GetLastWriteTimeUtc(marker) : null);
    }

    // 超過 48 小時未成功時的警告代碼。異機備份為選用，曾經送達過才監控，用來發現排程中斷。
    public IReadOnlyList<string> Warnings()
    {
        var (backup, copied) = LastSuccess();
        return FindWarnings(clock.GetUtcNow().UtcDateTime, backup, copied);
    }

    // 依最近時間判斷警告，日誌、/api/status 與系統總覽共用。
    public static IReadOnlyList<string> FindWarnings(DateTime nowUtc, DateTime? backup, DateTime? copied)
    {
        var limit = nowUtc.AddHours(-48);
        return
        [
            .. backup is null || backup < limit ? ["BACKUP_STALE"] : Array.Empty<string>(),
            .. copied < limit ? ["BACKUP_COPY_STALE"] : Array.Empty<string>(),
        ];
    }

    // 備份時間在服務時區的日期。
    static DateOnly LocalDay(BackupFile backup) => LocalTime.DateIn(backup.CreatedAtUtc, LocalTime.Default);

    [GeneratedRegex(@"^nextcuex-(\d{8}T\d{6}Z)-([a-z-]+)\.db$")]
    private static partial Regex NamePattern();
}
