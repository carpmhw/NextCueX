namespace NextCueX.Core;

/// <summary>一次嘗試的結果。Sent 只代表 ntfy 已接受。NotSent 必須是確定沒有被接受，無法確定時一律為 Unknown。</summary>
public enum SendOutcome { Sent, NotSent, Unknown }

/// <summary>
/// 沒有確認成功的原因，只有固定的分類，不保存原始錯誤。
/// Rejected 為 401 或 403，可能來自 Cloudflare Access 或 ntfy，不推斷是哪一個。Upstream 為其他 HTTP 錯誤，Unclear 為無法判讀的回應。
/// </summary>
public enum SendFailure { Rejected, RateLimited, Connection, Timeout, Upstream, Unclear }

/// <summary>投遞的一次嘗試，供管理員追查重試經過。投遞本身只保留最後結果，因此逐次另存。</summary>
public sealed class DeliveryAttempt
{
    public int Id { get; private set; }
    public required int DeliveryId { get; init; }

    /// <summary>第幾次嘗試，與投遞的 Attempts 對應。升級前的嘗試沒有紀錄，因此不一定從 1 開始。</summary>
    public required int Number { get; init; }

    public required DateTime StartedAtUtc { get; init; }

    /// <summary>得到結果的時間。null 代表正在送出，或送出途中服務中斷。</summary>
    public DateTime? SettledAtUtc { get; private set; }

    public SendOutcome Outcome { get; private set; } = SendOutcome.Unknown;
    public SendFailure? Failure { get; private set; }

    // 記錄這次的結果。與投遞的狀態分開，先前結果未知時，這次遭拒也要如實留下。
    public void Settle(DateTime nowUtc, SendOutcome outcome, SendFailure? failure) =>
        (SettledAtUtc, Outcome, Failure) = (nowUtc, outcome, failure);
}
