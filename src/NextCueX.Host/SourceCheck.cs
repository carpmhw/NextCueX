namespace NextCueX.Host;

public static class SourceCheck
{
    // 只接受清單內的 Host 與 Origin，防止惡意網頁藉由 DNS 重新繫結存取本機服務。
    // 不使用內建的 HostFiltering，因為它回 400 且不檢查 Origin。缺少設定時一律拒絕。
    public static void UseSourceCheck(this WebApplication app)
    {
        var hosts = ReadList(app.Configuration, "NextCueX:AllowedHosts");
        var origins = ReadList(app.Configuration, "NextCueX:AllowedOrigins");
        app.Use(async (context, next) =>
        {
            var origin = context.Request.Headers.Origin;
            if (hosts.Contains(context.Request.Host.Host) && (origin.Count == 0 || origins.Contains(origin.ToString())))
            {
                await next();
                return;
            }
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new ErrorBody("SOURCE_NOT_ALLOWED", "Host 或 Origin 不在允許清單。"));
        });
    }

    // 以分號分隔，讓環境變數能一次覆寫整份清單。
    internal static HashSet<string> ReadList(IConfiguration configuration, string key) => new(
        (configuration[key] ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        StringComparer.OrdinalIgnoreCase);
}
