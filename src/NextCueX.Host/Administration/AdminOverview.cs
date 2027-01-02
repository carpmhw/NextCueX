using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NextCueX.Core;
using NextCueX.Infrastructure;

namespace NextCueX.Host;

/// <summary>啟動時記下、執行期間不變的資訊。憑證取自實際載入的內容，更換檔案後須重新啟動才會改變。</summary>
public sealed record AdminRuntime(DateTime StartedAtUtc, DateTime CertificateExpiresAtUtc);

/// <summary>SizeBytes 只計資料庫主檔，不含尚未併入的 WAL。</summary>
public sealed record DatabaseOverview(long SizeBytes, int Tasks, int Events, int Deliveries);

/// <summary>投遞概況與各摘要的下次時間，取自投遞診斷與摘要排程，兩處的數字才會一致。時間為 null 代表沒有紀錄。</summary>
public sealed record NotificationOverview(bool Enabled, bool Isolated, int PendingReminders, int Failing,
    DateTime? LastAcceptedAtUtc, DateTime? LastFailedAtUtc, DateTime? LastUnknownAtUtc, IReadOnlyList<NextSummary> Summaries);

/// <summary>
/// 系統總覽，只含可供管理員查看的欄位。Warnings 依建議的處理順序排列。
/// Database、Backup 與 Notifications 為 null 代表讀取失敗，不可當成零或沒有紀錄。
/// </summary>
public sealed record OverviewView(DateTime AsOfUtc, string Version, DateTime StartedAtUtc, DateTime CertificateExpiresAtUtc,
    IReadOnlyList<string> Warnings, DatabaseOverview? Database, BackupReport? Backup, NotificationOverview? Notifications);

/// <summary>彙整維運資訊的唯讀查詢，不觸發備份、補送或連線。</summary>
public sealed class AdminOverview(AdminRuntime runtime, NextCueXDbContext db, StoragePaths paths, BackupStore backups,
    DeliveryDiagnostics deliveries, SummarySchedule summaries, NotificationOptions options, TimeProvider clock, ILogger<AdminOverview> logger)
{
    // 讀取目前的狀態。各區塊分開讀取，其中一項失敗時其餘仍可查看。
    public async Task<OverviewView> GetAsync(CancellationToken ct)
    {
        var now = LocalTime.Now(clock).Utc;
        var database = await ReadAsync("資料庫統計", async () => new DatabaseOverview(new FileInfo(paths.Database).Length,
            await db.Tasks.CountAsync(ct), await db.TaskEvents.CountAsync(ct), await db.Deliveries.CountAsync(ct)));
        var backup = await ReadAsync("備份", () => Task.FromResult(backups.Inspect()));
        var notifications = await ReadAsync("通知狀態", async () =>
        {
            var stats = await deliveries.GetDeliveryStatsAsync(now, new(), ct);
            return new NotificationOverview(stats.Enabled, stats.Isolated, stats.PendingReminders, stats.Failing,
                stats.LastAcceptedAtUtc, stats.LastFailedAtUtc, stats.LastUnknownAtUtc, (await summaries.GetNextSummariesAsync(now, ct)).Items);
        });

        var remaining = runtime.CertificateExpiresAtUtc - now;
        var stale = backup is null ? [] : BackupStore.FindWarnings(now, backup.LastBackupAtUtc, backup.LastCopiedAtUtc);
        string[] warnings =
        [
            .. Flag("CERTIFICATE_EXPIRED", remaining <= TimeSpan.Zero),
            .. Flag("DATABASE_UNREADABLE", database is null),
            .. Flag("BACKUP_UNREADABLE", backup is null),
            .. stale,
            .. Flag("NOTIFICATION_UNREADABLE", notifications is null),
            .. Flag("NOTIFICATION_FAILING", notifications is { Enabled: true, Isolated: false, Failing: > 0 }), // 與 /api/status 相同，停用或隔離時不告警
            .. Flag("CERTIFICATE_EXPIRING", remaining > TimeSpan.Zero && remaining <= TimeSpan.FromDays(30)),
            .. Flag("NOTIFICATION_ISOLATED", options.Isolated), // 由部署設定決定，統計讀取失敗時仍須提醒
        ];
        return new(now, typeof(Program).Assembly.GetName().Version!.ToString(3), runtime.StartedAtUtc, runtime.CertificateExpiresAtUtc,
            warnings, database, backup, notifications);
    }

    // 條件成立時列出代碼。
    static string[] Flag(string code, bool active) => active ? [code] : [];

    // 讀取一個區塊，檔案或資料庫無法讀取時回傳 null，由畫面標明無法取得。原因只寫入日誌，可能含有路徑。
    async Task<T?> ReadAsync<T>(string name, Func<Task<T>> read) where T : class
    {
        try
        {
            return await read();
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "系統總覽無法讀取{Name}", name);
            return null;
        }
    }
}
