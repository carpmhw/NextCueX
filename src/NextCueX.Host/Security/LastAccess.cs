using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Data.Sqlite;
using NextCueX.Core;

namespace NextCueX.Host;

public static class LastAccess
{
    // 記錄 Client 最近一次成功存取。須放在授權之後，被拒絕或超過限流的請求不會到達這裡。
    // 健康檢查與不存在的路徑不需授權，即使附上憑證也不算存取。
    public static void UseLastAccess(this WebApplication app) => app.Use(async (context, next) =>
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<IAuthorizeData>() is not null)
        {
            var id = int.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var now = LocalTime.Now(context.RequestServices.GetRequiredService<TimeProvider>()).Utc;
            try
            {
                await context.RequestServices.GetRequiredService<IClientStore>().TouchAsync(id, now, context.RequestAborted);
            }
            catch (SqliteException error)
            {
                // 磁碟已滿等情況仍須能查看待辦，因此只影響統計，不中斷請求。
                context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(LastAccess))
                    .LogWarning("無法更新最近存取時間，SQLite 錯誤 {Code}", error.SqliteErrorCode);
            }
        }
        await next();
    });
}
