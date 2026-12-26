using Microsoft.EntityFrameworkCore;
using NextCueX.Core;

namespace NextCueX.Infrastructure;

/// <summary>通知設定已由部署設定移入資料庫的標記，只有一筆。有標記就不再讀取部署設定，後台的停用與變更才不會被舊設定蓋掉。</summary>
public sealed class NotificationSetup
{
    public int Id { get; init; } = 1;
    public required DateTime CompletedAtUtc { get; init; }
}

public sealed class SqliteNotificationStore(NextCueXDbContext db) : INotificationStore
{
    // 不追蹤也不快取。隔離模式不會執行移轉，因此可能還沒有任何內容。
    public async Task<NotificationChannel> GetAsync(CancellationToken ct) =>
        await db.NotificationSettings.AsNoTracking().SingleOrDefaultAsync(ct) ?? new();
}
