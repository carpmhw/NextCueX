namespace NextCueX.Core;

/// <summary>修改摘要排程，未提供的報別維持原值。</summary>
public sealed record UpdateSummaries(string? RequestId, int? ExpectedVersion, SummaryPlan? Daily = null, SummaryPlan? Weekly = null, SummaryPlan? Evening = null);

/// <summary>發送一則模擬摘要。ExpectedVersion 為通知設定的版本，確保送到使用者看到的目的地。</summary>
public sealed record TestSummary(string? RequestId, int? ExpectedVersion, DeliveryKind Kind);

/// <summary>摘要排程的顯示內容。Version 為 0 代表尚未儲存，目前沿用部署設定。</summary>
public sealed record SummarySettingsView(int Version, SummaryPlan Daily, SummaryPlan Weekly, SummaryPlan Evening, bool Isolated)
{
    // 由偏好轉成顯示內容。
    public static SummarySettingsView From(SummarySettings settings, bool isolated) =>
        new(settings.Version, settings.Daily, settings.Weekly, settings.Evening, isolated);
}

public sealed record SummaryPreviewGroup(string Label, int Count);

/// <summary>
/// 以目前待辦計算的內容概況，只有筆數，不含標題。Date 為模擬所用的服務日期，SkipEmpty 為已儲存的空報偏好。
/// 只代表內容，不代表會送出。
/// </summary>
public sealed record SummaryPreview(DeliveryKind Kind, DateOnly Date, DateOnly From, DateOnly To, IReadOnlyList<SummaryPreviewGroup> Groups, int Total, bool SkipEmpty);

/// <summary>
/// 一種摘要下一個尚未排定的時段。Due 代表已到時段，即將由排程處理。
/// PeriodHandled 代表原本有更早的時段，但該期別已處理過而跳過，例如送出後又把當天的時間改晚。
/// </summary>
public sealed record NextSummary(DeliveryKind Kind, bool Enabled, DateTime? NextAtUtc, bool Due, bool PeriodHandled);

/// <summary>
/// 各摘要的下一個時段。Enabled 為通知的開關，Isolated 優先於它，兩者都使下次時間為空。
/// 只說明排程，不預判是否因空報略過；重試中的投遞另看投遞紀錄。
/// </summary>
public sealed record NextSummaries(DateTime AsOfUtc, string TimeZone, bool Enabled, bool Isolated, IReadOnlyList<NextSummary> Items);
