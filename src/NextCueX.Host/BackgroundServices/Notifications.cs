using NextCueX.Core;
using NextCueX.Infrastructure;

namespace NextCueX.Host;

public static class Notifications
{
    public const string HttpClientName = "ntfy";

    // 讓後台測試和排程投遞共用用戶端設定；通知開關仍由資料庫即時決定。
    public static void AddNotifications(this IServiceCollection services)
    {
        services.AddSingleton(provider => ReadOptions(provider.GetRequiredService<IConfiguration>()));
        services.AddSingleton<ICredentialProtector, CredentialProtector>();
        services.AddScoped<INotificationStore, SqliteNotificationStore>();
        services.AddScoped<NotificationState>();
        services.AddScoped<NotificationService>();
        services.AddScoped<ReminderService>();
        // 入口可能拒絕空白 User-Agent，統一使用服務名稱與建置版本識別請求。
        services.AddHttpClient(HttpClientName, http =>
            {
                http.Timeout = Timeout.InfiniteTimeSpan;
                http.DefaultRequestHeaders.UserAgent.Add(new("NextCueX", typeof(Notifications).Assembly.GetName().Version!.ToString(3)));
            })
            .ConfigurePrimaryHttpMessageHandler(NtfyNotifier.CreateHandler)
            .RemoveAllLoggers(); // 標頭含有憑證，不記錄每次請求。
        services.AddScoped(provider => new NtfyNotifier(provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName),
            provider.GetRequiredService<TimeProvider>()));
        services.AddScoped<INotificationTester>(provider => provider.GetRequiredService<NtfyNotifier>());
        services.AddScoped<NotificationDispatcher>();
        services.AddScoped<DeliveryDiagnostics>();
        services.AddHostedService<NotificationSchedule>();
    }

    // 讀取部署端的開關。隔離的值無法辨識時會拒絕啟動，不會當成沒有設定。
    static NotificationOptions ReadOptions(IConfiguration configuration) => new(configuration.GetValue<bool>("NextCueX:NotificationIsolation"),
        configuration.GetValue<bool>("NextCueX:Summary:Daily"), configuration.GetValue<bool>("NextCueX:Summary:Weekly"));
}

/// <summary>每 10 秒檢查一次到期的通知。以資料庫為準而非記憶體計時，重啟或調整時鐘都不會遺漏。停用時仍持續檢查，後台啟用後才會自動恢復。</summary>
public sealed class NotificationSchedule(IServiceScopeFactory scopes, TimeProvider clock, ILogger<NotificationSchedule> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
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
