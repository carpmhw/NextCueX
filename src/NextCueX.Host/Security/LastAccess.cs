using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Data.Sqlite;
using NextCueX.Core;

namespace NextCueX.Host;

/// <summary>
/// 記錄 Client 最近一次成功存取。須放在授權之後，被拒絕或超過限流的請求不會到達這裡。
/// 同一個 Client 同一秒只由一個請求更新。即使沒有資料要改，UPDATE 仍須取得寫入鎖，手機頁同時送出的請求會因此互相等待。
/// </summary>
public sealed class LastAccess(RequestDelegate next, ILogger<LastAccess> logger)
{
    /// <summary>各 Client 已有請求負責更新的時間。只用來省略重複的更新，不可作為 Client 是否有效的依據，驗證仍每次查詢資料庫。</summary>
    readonly ConcurrentDictionary<int, DateTime> _claimed = new();

    // 健康檢查與不存在的路徑不需授權，即使附上憑證也不算存取。
    public async Task InvokeAsync(HttpContext context, IClientStore clients, TimeProvider clock)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<IAuthorizeData>() is not null)
        {
            var id = int.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var now = LocalTime.Now(clock).Utc;
            if (Claim(id, now))
                await RecordAsync(clients, id, now, context.RequestAborted);
        }
        await next(context);
    }

    // 同時到達的請求只有一個會取得 true，其餘不必等它完成。
    bool Claim(int id, DateTime now)
    {
        while (true)
        {
            if (!_claimed.TryGetValue(id, out var last))
            {
                if (_claimed.TryAdd(id, now))
                    return true;
            }
            else if (last >= now)
                return false;
            else if (_claimed.TryUpdate(id, now, last))
                return true;
        }
    }

    // 沒有完成時放棄負責，同一秒的下一個請求才會補記。只移除自己登記的時間，不影響之後的請求。
    async Task RecordAsync(IClientStore clients, int id, DateTime now, CancellationToken ct)
    {
        var recorded = false;
        try
        {
            await clients.TouchAsync(id, now, ct);
            recorded = true;
        }
        catch (SqliteException error)
        {
            // 磁碟已滿等情況仍須能查看待辦，因此只影響統計，不中斷請求。
            logger.LogWarning("無法更新最近存取時間，SQLite 錯誤 {Code}", error.SqliteErrorCode);
        }
        finally
        {
            if (!recorded)
                _claimed.TryRemove(new(id, now));
        }
    }
}
