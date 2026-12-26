using Microsoft.EntityFrameworkCore;
using NextCueX.Core;

namespace NextCueX.Infrastructure;

/// <summary>通知設定的一次性移轉。完成後以資料庫為唯一來源，不再讀取部署設定。</summary>
public static class NotificationImport
{
    // 判斷是否已完成。資料庫可能不存在或仍是舊結構，因此先確認資料表。
    public static bool IsCompleted(StoragePaths paths)
    {
        if (!File.Exists(paths.Database))
            return false;
        using var connection = Database.Open(paths.Database);
        return Database.Execute(connection, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='NotificationSetups'") is not null
            && Database.Execute(connection, "SELECT 1 FROM NotificationSetups") is not null;
    }

    // 升級結構，並在單一交易寫入設定、完成標記與紀錄。channel 須已驗證並加密，空白代表停用。
    // 同一次啟動已因匯入 Client 而備份並升級時，不再重複備份。
    public static void Complete(StoragePaths paths, TimeProvider clock, NotificationChannel channel)
    {
        using var db = Database.Context(paths.Database);
        new BackupStore(paths, clock).Upgrade(db);

        var now = LocalTime.Now(clock).Utc;
        db.NotificationSettings.Add(channel);
        db.NotificationSetups.Add(new() { CompletedAtUtc = now });
        if (channel.Url is not null)
            db.AuditEntries.Add(new() { OccurredAtUtc = now, Action = AuditAction.ImportNotifications, Target = NotificationService.AuditTarget });
        db.SaveChanges(); // 單次儲存即為一個交易
    }

    // 清除通知憑證並停用通知，回傳是否有內容可清除。只由操作者明確執行，啟動流程不可自動呼叫，
    // 因為金鑰可能只是暫時沒有掛載。
    public static bool Reset(StoragePaths paths, TimeProvider clock)
    {
        if (!IsCompleted(paths))
            throw new InvalidOperationException("通知設定尚未移入資料庫，沒有需要清除的憑證。");
        using var db = Database.Context(paths.Database);
        new BackupStore(paths, clock).Upgrade(db);
        var channel = db.NotificationSettings.Single();
        if (channel.Token is null)
            return false;
        db.AuditEntries.Add(new()
        {
            OccurredAtUtc = LocalTime.Now(clock).Utc, Action = AuditAction.ResetNotifications, Target = NotificationService.AuditTarget, Detail = channel.Reset(),
        });
        db.SaveChanges();
        return true;
    }
}
