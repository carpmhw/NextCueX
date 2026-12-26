namespace NextCueX.Core;

/// <summary>部署端的通知設定。Isolated 供還原演練使用，優先於資料庫，後台無法解除。摘要只在通知啟用時送出。</summary>
public sealed record NotificationOptions(bool Isolated = false, bool DailySummary = false, bool WeeklySummary = false);

/// <summary>修改通知設定，未提供的欄位維持原值。憑證為空白時也視為未提供。</summary>
public sealed record UpdateNotifications(string? RequestId, int? ExpectedVersion, bool? Enabled = null, string? Url = null, string? Topic = null,
    string? Token = null, bool? AccessEnabled = null, string? AccessClientId = null, string? AccessClientSecret = null);

/// <summary>執行測試。只針對使用者看到的已儲存版本，期間若已被修改則不執行。</summary>
public sealed record TestNotifications(string? RequestId, int? ExpectedVersion);

/// <summary>可顯示的通知設定。憑證只說明是否已設定。</summary>
public sealed record NotificationView(int Version, bool Enabled, string? Url, string? Topic, bool AccessEnabled,
    bool HasToken, bool HasAccessClientId, bool HasAccessClientSecret, bool Isolated)
{
    // 由設定轉成顯示內容。
    public static NotificationView From(NotificationChannel channel, bool isolated) => new(channel.Version, channel.Enabled, channel.Url, channel.Topic,
        channel.AccessEnabled, channel.Token is not null, channel.AccessClientId is not null, channel.AccessClientSecret is not null, isolated);
}

/// <summary>
/// 測試結果。Succeeded 在連線測試代表帳號有效，在測試通知代表 ntfy 已接受，都不代表手機已收到。
/// Unknown 包含逾時、中斷，以及回應無法判讀。
/// </summary>
public enum NotificationTestOutcome { Succeeded, Rejected, Redirected, Anonymous, Unreachable, Failed, Unknown }

/// <summary>Version 為測試當時的設定版本。</summary>
public sealed record NotificationTestResult(NotificationTestOutcome Outcome, int Version);
