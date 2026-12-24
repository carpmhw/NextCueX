using System.Text.RegularExpressions;
using NextCueX.Core;
using NextCueX.Infrastructure;

namespace NextCueX.Host;

public static partial class Notifications
{
    public const string HttpClientName = "ntfy";

    // 註冊提醒與通知。未設定 ntfy 時只保留查詢與取消，不啟動排程。
    public static void AddNotifications(this IServiceCollection services)
    {
        services.AddScoped<ReminderService>();
        services.AddSingleton(provider => ReadOptions(provider.GetRequiredService<IConfiguration>()));
        services.AddSingleton(provider => ReadNtfy(provider.GetRequiredService<IConfiguration>())!);
        // 不記錄每次請求，也不跟隨轉址，避免憑證被送往其他主機。
        services.AddHttpClient(HttpClientName, http => http.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(5) })
            .RemoveAllLoggers();
        services.AddScoped(provider => new NtfyNotifier(provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName),
            provider.GetRequiredService<NtfySettings>(), provider.GetRequiredService<TimeProvider>()));
        services.AddScoped<NotificationDispatcher>();
        services.AddHostedService<NotificationSchedule>();
    }

    // 讀取開關。摘要沒有管道可送時視為設定錯誤，不默默忽略。
    static NotificationOptions ReadOptions(IConfiguration configuration)
    {
        var options = new NotificationOptions(ReadNtfy(configuration) is not null,
            configuration.GetValue<bool>("NextCueX:Summary:Daily"), configuration.GetValue<bool>("NextCueX:Summary:Weekly"));
        return options.Enabled || !(options.DailySummary || options.WeeklySummary)
            ? options
            : throw new InvalidOperationException("早報與週報需要先設定 NextCueX:Ntfy，拒絕啟動。");
    }

    // 讀取 ntfy 連線設定。Url 留空代表停用，填寫後其餘欄位也必須完整。
    static NtfySettings? ReadNtfy(IConfiguration configuration)
    {
        var section = configuration.GetSection("NextCueX:Ntfy");
        if (section["Url"] is not { Length: > 0 } text)
            return null;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.AbsolutePath != "/")
            throw new InvalidOperationException("NextCueX:Ntfy:Url 須為不含路徑的 http 或 https 網址，拒絕啟動。");
        if (section["Topic"] is not { } topic || !TopicPattern().IsMatch(topic))
            throw new InvalidOperationException("NextCueX:Ntfy:Topic 只可使用英數字、- 與 _，最多 64 字元，拒絕啟動。");
        return section["Token"] is { Length: > 0 } token
            ? new(url, topic, token)
            : throw new InvalidOperationException("未設定 NextCueX:Ntfy:Token，拒絕啟動。");
    }

    [GeneratedRegex("^[-_A-Za-z0-9]{1,64}$")]
    private static partial Regex TopicPattern();
}

/// <summary>每 10 秒檢查一次到期的通知。以資料庫為準而非記憶體計時，重啟或調整時鐘都不會遺漏。</summary>
public sealed class NotificationSchedule(
    IServiceScopeFactory scopes, NotificationOptions options, TimeProvider clock, ILogger<NotificationSchedule> logger) : BackgroundService
{
    // 未設定通知管道時不執行。
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
            return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<NotificationDispatcher>().RunAsync(stoppingToken);
            }
            // 背景服務的例外會讓整個程式停止。通知故障不可影響待辦操作，因此全部攔下，下一輪再試。
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(error, "檢查通知時發生錯誤，稍後重試");
            }
        }
    }
}
