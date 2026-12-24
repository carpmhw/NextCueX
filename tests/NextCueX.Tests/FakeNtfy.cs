using System.Net;
using System.Text.Json.Nodes;

namespace NextCueX.Tests;

/// <summary>代替 ntfy 伺服器，記錄收到的請求，並可模擬各種故障。</summary>
public sealed class FakeNtfy : HttpMessageHandler
{
    public const string Token = "tk_secret0123456789";

    /// <summary>已到達伺服器的請求，不論客戶端是否收到回應。</summary>
    public List<JsonObject> Received { get; } = [];

    /// <summary>無法連線，請求沒有到達。</summary>
    public bool Down { get; set; }

    /// <summary>請求已到達，但連線在回應前中斷。</summary>
    public bool LoseResponse { get; set; }

    /// <summary>請求已到達，但遲遲不回應。</summary>
    public bool Hang { get; set; }

    public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

    /// <summary>收到請求時先執行，用來模擬送出期間的其他操作。</summary>
    public Func<Task>? During { get; set; }

    /// <summary>每則通知的「標題|內容」。</summary>
    public string[] Messages => [.. Received.Select(r => $"{r["title"]}|{r["message"]}")];

    /// <summary>每則通知的序號，重送時應相同。</summary>
    public string[] Keys => [.. Received.Select(r => (string)r["sequence_id"]!)];

    /// <summary>檢查請求格式與憑證後，依目前設定回應。</summary>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Down)
            throw new HttpRequestException(HttpRequestError.ConnectionError);
        Assert.Equal("POST http://ntfy/", $"{request.Method} {request.RequestUri}");
        Assert.Equal($"Bearer {Token}", request.Headers.Authorization!.ToString());
        var text = await request.Content!.ReadAsStringAsync(cancellationToken);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(text), 1, 8192); // ntfy 的 JSON 上限，超過回 413
        var body = JsonNode.Parse(text)!.AsObject();
        Assert.Equal(["message", "sequence_id", "title", "topic"], body.Select(p => p.Key).Order());
        Received.Add(body);
        if (During is { } action)
            await action();
        if (Hang)
            await Task.Delay(Timeout.Infinite, cancellationToken);
        if (LoseResponse)
            throw new HttpRequestException(HttpRequestError.ResponseEnded);
        return new HttpResponseMessage(Status);
    }

    /// <summary>服務重新啟動時會釋放處理器，但測試仍要沿用同一個，因此不釋放。</summary>
    protected override void Dispose(bool disposing) { }
}
