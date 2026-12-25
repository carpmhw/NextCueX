using Microsoft.Data.Sqlite;
using NextCueX.Core;
using NextCueX.Infrastructure;

namespace NextCueX.Host;

/// <summary>
/// 每小時檢查一次，今天還沒有備份就補做。
/// 不固定在某個時刻執行，主機在該時刻關機或備份失敗時才不會整天沒有備份。
/// </summary>
public sealed class BackupSchedule(BackupStore backups, TimeProvider clock, ILogger<BackupSchedule> logger) : BackgroundService
{
    // 啟動時先檢查一次，之後每小時重複。
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), clock);
        do
        {
            RunOnce();
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // 備份失敗不可中斷服務，只記錄後於下次重試；持續失敗則由 48 小時警告提醒。
    void RunOnce()
    {
        try
        {
            if (!backups.HasDailyFor(LocalTime.DateIn(clock.GetUtcNow().UtcDateTime, LocalTime.Default)))
            {
                var backup = backups.Create(BackupStore.Daily);
                backups.Prune();
                logger.LogInformation("每日備份完成：{File}", Path.GetFileName(backup.Path));
            }
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            logger.LogError(error, "每日備份失敗，一小時後重試");
        }
        foreach (var warning in backups.Warnings())
            logger.LogWarning("{Code}：{Message}", warning, warning == "BACKUP_STALE"
                ? "最近 48 小時內沒有成功的備份" : "最近 48 小時內沒有備份送達另一台裝置");
    }
}
