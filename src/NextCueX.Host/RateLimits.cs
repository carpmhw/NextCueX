using System.Threading.RateLimiting;

namespace NextCueX.Host;

public static class RateLimits
{
    // 每個客戶端每分鐘 120 次，REST 與 MCP 合計。未通過驗證的請求共用一份額度，因此大量嘗試不會影響正常客戶端。
    // 不依來源 IP 區分，因為經過通道的請求都來自同一個位址，而標頭內的位址可以偽造。
    public static void AddRateLimits(this IServiceCollection services) => services.AddRateLimiter(options =>
    {
        options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            RateLimitPartition.GetFixedWindowLimiter(context.User.Identity?.Name ?? "",
                _ => new() { PermitLimit = 120, Window = TimeSpan.FromMinutes(1) }));
        options.OnRejected = async (context, cancel) =>
        {
            context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.HttpContext.Response.Headers.RetryAfter = "60";
            await context.HttpContext.Response.WriteAsJsonAsync(new ErrorBody("RATE_LIMITED", "請求過於頻繁，請於一分鐘後再試。"), cancel);
        };
    });
}
