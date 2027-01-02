using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using NextCueX.Core;

namespace NextCueX.Infrastructure;

/// <summary>
/// 將通知交給 ntfy，也供後台測試。成功只代表伺服器已接受，無法得知手機是否顯示。
/// 每次請求各自帶入目的地與憑證，不保留前一次的設定。
/// </summary>
public sealed class NtfyNotifier(HttpClient http, TimeProvider clock) : INotificationTester
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// ntfy 限制內容 4096 位元組、整份 JSON 8192 位元組，超過都會拒絕。
    /// 表情符號在 JSON 中會跳脫成三倍長度，因此以 2500 為上限，約 830 個中文字。
    /// </summary>
    const int MaxMessageBytes = 2500;

    /// <summary>回應的讀取上限。ntfy 的回應遠小於此，超過時必定不是 ntfy。</summary>
    const int MaxResponseBytes = 64 * 1024;

    /// <summary>一次請求的結果。Outcome 為 Sent 只代表收到 2xx，內容仍須由呼叫端核對。</summary>
    sealed record Reply(SendOutcome Outcome, SendFailure? Failure, string? Error, int? Status = null, JsonElement Body = default);

    // 建立只連往指定目的地的連線處理器：不跟隨轉址、不共用 Cookie，也不經過環境變數指定的代理，憑證才不會送到其他主機。
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(5), ConnectCallback = ConnectAsync,
    };

    // 自行解析並連線，讓檢查過的位址就是實際連線的位址。HTTP 會以明文傳送憑證，因此只連到內網。
    static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
        if (context.InitialRequestMessage.RequestUri!.Scheme == Uri.UriSchemeHttp)
            addresses = [.. addresses.Where(NotificationRules.IsTrusted)];
        if (addresses.Length == 0)
            throw new IOException("HTTP 只能連到內網位址。");
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose(); // 尚未交給串流管理，須自行釋放
            throw;
        }
    }

    // 送出一則通知。錯誤只回傳原因，不含內容與憑證，可直接寫入日誌與投遞紀錄。
    public async Task<(SendOutcome Outcome, SendFailure? Failure, string? Error)> SendAsync(NotificationTarget target, string key, string title, string message, CancellationToken ct)
    {
        var reply = await PublishAsync(target, key, title, message, ct);
        return (reply.Outcome, reply.Failure, reply.Error);
    }

    // 核對帳號。ntfy 對未登入者也回 200，因此必須確認回應中的身分，而不是只看狀態碼。
    public async Task<NotificationTestOutcome> CheckAccountAsync(NotificationTarget target)
    {
        var reply = await RequestAsync(target, HttpMethod.Get, "/v1/account", null, CancellationToken.None);
        if (reply.Status is 404 or 405)
            return NotificationTestOutcome.Unknown; // 上游不支援這項查詢
        if (reply.Outcome != SendOutcome.Sent)
            return Explain(reply);
        return (Text(reply.Body, "username"), Text(reply.Body, "role")) switch
        {
            ("*", _) or (_, "anonymous") => NotificationTestOutcome.Anonymous,
            ({ Length: > 0 }, "user" or "admin") => NotificationTestOutcome.Succeeded,
            _ => NotificationTestOutcome.Unknown,
        };
    }

    // 發布固定內容。每次使用新的序號，手機才會顯示成新的通知，也不會覆蓋既有提醒。
    public Task<NotificationTestOutcome> PublishTestAsync(NotificationTarget target) =>
        PublishSampleAsync(target, "NextCueX 測試通知", "這是由管理後台送出的測試。");

    // 發布由呼叫端提供的範例，序號規則與測試通知相同。
    public async Task<NotificationTestOutcome> PublishSampleAsync(NotificationTarget target, string title, string message) =>
        Explain(await PublishAsync(target, $"test-{Guid.NewGuid():N}", title, message, CancellationToken.None));

    // 發布並核對回應。代理或登入頁也可能回 200，須看到 ntfy 的訊息識別碼與相同主題才算接受。
    async Task<Reply> PublishAsync(NotificationTarget target, string key, string title, string message, CancellationToken ct)
    {
        var content = JsonContent.Create(new { topic = target.Topic, title, message = Truncate(message), sequence_id = key });
        var reply = await RequestAsync(target, HttpMethod.Post, "/", content, ct);
        return reply.Outcome != SendOutcome.Sent
            || (Text(reply.Body, "id") is { Length: > 0 } && Text(reply.Body, "event") == "message" && Text(reply.Body, "topic") == target.Topic)
            ? reply : new(SendOutcome.Unknown, SendFailure.Unclear, "回應不是 ntfy 的訊息");
    }

    // 送出一次請求，不重試。
    async Task<Reply> RequestAsync(NotificationTarget target, HttpMethod method, string path, HttpContent? content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, target.Url + path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.Token);
        if (target.AccessClientId is not null)
        {
            request.Headers.Add("CF-Access-Client-Id", target.AccessClientId);
            request.Headers.Add("CF-Access-Client-Secret", target.AccessClientSecret);
        }
        using var timeout = new CancellationTokenSource(Timeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                // 中間代理的逾時或斷線，後方的 ntfy 可能已經接受。520 與 524 為 Cloudflare 的同類代碼。
                var failure = status switch { 401 or 403 => SendFailure.Rejected, 429 => SendFailure.RateLimited, _ => SendFailure.Upstream };
                return new(status is 502 or 504 or 520 or 524 ? SendOutcome.Unknown : SendOutcome.NotSent, failure, $"HTTP {status}", status);
            }
            await response.Content.LoadIntoBufferAsync(MaxResponseBytes, linked.Token);
            return new(SendOutcome.Sent, null, null, status, await ReadJsonAsync(response.Content));
        }
        catch (HttpRequestException error)
        {
            return error.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError
                ? new(SendOutcome.NotSent, SendFailure.Connection, "無法連線")
                // 回應過大或格式錯誤時連線沒有問題，不可歸為連線失敗
                : new(SendOutcome.Unknown, error.HttpRequestError is HttpRequestError.ConfigurationLimitExceeded or HttpRequestError.InvalidResponse
                    ? SendFailure.Unclear : SendFailure.Connection, "連線中斷");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 不是由整體時限觸發，即為尚未建立連線就逾時，請求確定沒有送出
            return timeout.IsCancellationRequested ? new(SendOutcome.Unknown, SendFailure.Timeout, "逾時") : new(SendOutcome.NotSent, SendFailure.Connection, "無法連線");
        }
    }

    // 解析回應。內容不可信任，不是 JSON 時視為空白，由呼叫端判定為無法確認。
    static async Task<JsonElement> ReadJsonAsync(HttpContent content)
    {
        try
        {
            return JsonSerializer.Deserialize<JsonElement>(await content.ReadAsByteArrayAsync());
        }
        catch (JsonException)
        {
            return default;
        }
    }

    // 讀取文字欄位，不存在或型別不符時為 null。
    static string? Text(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // 轉成給管理員看的結果。401 與 403 可能來自 Access 或 ntfy，無法分辨時不推測。
    static NotificationTestOutcome Explain(Reply reply) => reply switch
    {
        { Outcome: SendOutcome.Sent } => NotificationTestOutcome.Succeeded,
        { Status: 401 or 403 } => NotificationTestOutcome.Rejected,
        { Status: >= 300 and < 400 } => NotificationTestOutcome.Redirected,
        { Outcome: SendOutcome.Unknown } => NotificationTestOutcome.Unknown,
        { Status: null } => NotificationTestOutcome.Unreachable,
        _ => NotificationTestOutcome.Failed,
    };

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
