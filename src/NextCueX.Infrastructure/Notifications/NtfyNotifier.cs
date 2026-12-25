using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;

namespace NextCueX.Infrastructure;

/// <summary>NotSent 必須是確定沒有被接受，無法確定時一律為 Unknown。</summary>
public enum SendOutcome { Sent, NotSent, Unknown }

/// <summary>Url 為 ntfy 伺服器位址，不含主題。</summary>
public sealed record NtfySettings(Uri Url, string Topic, string Token);

/// <summary>將通知交給 ntfy。成功只代表伺服器已接受，無法得知手機是否顯示。</summary>
public sealed class NtfyNotifier(HttpClient http, NtfySettings settings, TimeProvider clock)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// ntfy 限制內容 4096 位元組、整份 JSON 8192 位元組，超過都會拒絕。
    /// 表情符號在 JSON 中會跳脫成三倍長度，因此以 2500 為上限，約 830 個中文字。
    /// </summary>
    const int MaxMessageBytes = 2500;

    // 送出一則通知。錯誤只回傳原因，不含內容與憑證，可直接寫入日誌與投遞紀錄。
    public async Task<(SendOutcome Outcome, string? Error)> SendAsync(string key, string title, string message, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, settings.Url)
        {
            Content = JsonContent.Create(new { topic = settings.Topic, title, message = Truncate(message), sequence_id = key }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);
        using var timeout = new CancellationTokenSource(Timeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            using var response = await http.SendAsync(request, linked.Token);
            return response.IsSuccessStatusCode ? (SendOutcome.Sent, null)
                // 中間代理的逾時或斷線，後方的 ntfy 可能已經接受
                : response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout ? (SendOutcome.Unknown, $"HTTP {(int)response.StatusCode}")
                : (SendOutcome.NotSent, $"HTTP {(int)response.StatusCode}");
        }
        catch (HttpRequestException error)
        {
            return error.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError
                ? (SendOutcome.NotSent, "無法連線")
                : (SendOutcome.Unknown, "連線中斷");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 不是由整體時限觸發，即為尚未建立連線就逾時，請求確定沒有送出
            return timeout.IsCancellationRequested ? (SendOutcome.Unknown, "逾時") : (SendOutcome.NotSent, "無法連線");
        }
    }

    // 依位元組截斷，不切斷字元。
    static string Truncate(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) <= MaxMessageBytes)
            return text;
        var kept = new StringBuilder();
        var bytes = 0;
        foreach (var rune in text.EnumerateRunes().TakeWhile(rune => (bytes += rune.Utf8SequenceLength) <= MaxMessageBytes - 3))
            kept.Append(rune.ToString());
        return kept.Append('…').ToString();
    }
}
