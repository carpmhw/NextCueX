using NextCueX.Core;
using NextCueX.Infrastructure;

namespace NextCueX.Host;

/// <summary>部署設定中的 NextCueX:Ntfy。只在通知設定尚未移入資料庫時讀取一次，之後不再使用。</summary>
public static class LegacyNotifications
{
    const string Key = "NextCueX:Ntfy";

    // 部署設定是否仍有通知設定。只填了部分欄位也算，漏填網址時才會指出錯誤，而不是默默停用。
    public static bool IsConfigured(IConfiguration configuration) =>
        new[] { "Url", "Topic", "Token" }.Any(name => !string.IsNullOrEmpty(configuration[$"{Key}:{name}"]));

    // 驗證並加密尚未移轉的設定，沒有設定時為停用的空白內容，已完成移轉時回傳 null。
    // 不修改資料庫，讓啟動流程能在任何寫入之前就發現錯誤。錯誤訊息只提設定位置，不可帶入憑證。
    public static NotificationChannel? Read(StoragePaths paths, IConfiguration configuration, ICredentialProtector protector, Lazy<SummaryDefaults> summaries)
    {
        if (NotificationImport.IsCompleted(paths))
            return null;
        var channel = new NotificationChannel();
        if (!IsConfigured(configuration))
        {
            return summaries.Value is { Daily: false, Weekly: false } ? channel
                : throw new InvalidOperationException("早報與週報需要先設定通知，拒絕啟動。請先移除 NextCueX:Summary 的設定，啟動後在後台完成「通知設定」，再到「摘要排程」開啟。");
        }
        var section = configuration.GetSection(Key);
        try
        {
            channel.Apply(new(null, null, true, section["Url"] ?? "", section["Topic"] ?? "", section["Token"], false), protector);
            return channel;
        }
        catch (TodoException error)
        {
            var position = error.Code switch
            {
                "NOTIFY_URL_INVALID" => $"{Key}:Url", "NOTIFY_TOPIC_INVALID" => $"{Key}:Topic", "NOTIFY_TOKEN_INVALID" => $"{Key}:Token", _ => Key,
            };
            throw new InvalidOperationException($"{position} 設定有誤，拒絕啟動：{error.Message}");
        }
    }
}
