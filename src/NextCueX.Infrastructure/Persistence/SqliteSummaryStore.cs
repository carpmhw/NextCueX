using Microsoft.EntityFrameworkCore;
using NextCueX.Core;

namespace NextCueX.Infrastructure;

public sealed class SqliteSummaryStore(NextCueXDbContext db, Lazy<SummaryDefaults> defaults) : ISummaryStore
{
    // 判斷是否已由後台儲存過。供啟動流程在升級結構之前決定是否仍需要部署設定，因此先確認資料表。
    public static bool IsSaved(StoragePaths paths)
    {
        if (!File.Exists(paths.Database))
            return false;
        using var connection = Database.Open(paths.Database);
        return Database.Execute(connection, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='SummarySettings'") is not null
            && Database.Execute(connection, "SELECT 1 FROM SummarySettings") is not null;
    }

    // 不追蹤也不快取。沒有儲存過時才解析部署設定。
    public async Task<SummarySettings> GetAsync(CancellationToken ct) =>
        await db.SummarySettings.AsNoTracking().SingleOrDefaultAsync(ct) ?? SummarySettings.From(defaults.Value);

    // 投遞鍵有唯一索引，直接比對即可。
    public async Task<IReadOnlySet<string>> FindKeysAsync(IReadOnlyList<string> keys, CancellationToken ct) =>
        (await db.Deliveries.Where(d => keys.Contains(d.Key)).Select(d => d.Key).ToListAsync(ct)).ToHashSet();
}
