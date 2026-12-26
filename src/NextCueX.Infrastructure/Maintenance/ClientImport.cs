using Microsoft.EntityFrameworkCore;
using NextCueX.Core;

namespace NextCueX.Infrastructure;

/// <summary>Client 名單的一次性初始化。完成後以資料庫為唯一來源，不再讀取部署設定。</summary>
public static class ClientImport
{
    // 判斷是否已完成。資料庫可能不存在或仍是舊結構，因此先確認資料表。
    public static bool IsCompleted(StoragePaths paths)
    {
        if (!File.Exists(paths.Database))
            return false;
        using var connection = Database.Open(paths.Database);
        return Database.Execute(connection, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='ClientSetups'") is not null
            && Database.Execute(connection, "SELECT 1 FROM ClientSetups") is not null;
    }

    // 升級結構，並在單一交易寫入名單、完成標記與紀錄。呼叫端須先驗證整份名單，失敗時才不會動到既有資料庫。
    // 既有資料庫先備份，因為升級後舊映像無法再開啟。
    public static void Complete(StoragePaths paths, TimeProvider clock, IReadOnlyList<Client> clients, AuditAction action)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(paths.Database)!);
        using var db = Database.Context(paths.Database);
        Database.RejectNewer(db);
        if (db.Database.GetAppliedMigrations().Any())
            new BackupStore(paths, clock).Create("pre-clients");
        db.Database.Migrate();

        var now = LocalTime.Now(clock).Utc;
        db.Clients.AddRange(clients);
        db.ClientSetups.Add(new() { CompletedAtUtc = now });
        db.AuditEntries.Add(new() { OccurredAtUtc = now, Action = action, Target = $"{clients.Count} 個 Client" });
        db.SaveChanges(); // 單次儲存即為一個交易
    }
}
