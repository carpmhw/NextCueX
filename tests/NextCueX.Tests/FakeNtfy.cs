using System.Net;
using System.Text.Json.Nodes;

namespace NextCueX.Tests;

/// <summary>代替 ntfy 伺服器，記錄收到的請求，並可模擬各種故障。</summary>
public sealed class FakeNtfy : HttpMessageHandler
{
    public const string Token = "tk_secret0123456789";

    /// <summary>可接受的「目的地|驗證標頭」。切換目的地的案例自行加入，沒有列出的組合視為憑證送錯主機。</summary>
    public HashSet<string> Accepted { get; } = [$"http://ntfy|Bearer {Token}"];

    /// <summary>所有請求的「方法 網址|Client ID|Client Secret」，包含連線檢查。</summary>
    public List<string> Requests { get; } = [];

    public List<string> UserAgents { get; } = [];
    public static string ExpectedUserAgent => $"NextCueX/{typeof(NextCueX.Host.Notifications).Assembly.GetName().Version!.ToString(3)}";

    /// <summary>取代預設的回應內容，用來模擬登入頁或其他服務。</summary>
    public string? Body { get; set; }

    /// <summary>/v1/account 回應的帳號與角色。</summary>
    public string Account { get; set; } = """{"username":"nextcuex","role":"user","limits":{"messages":17280}}""";

    /// <summary>已發布的通知，不論客戶端是否收到回應。</summary>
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

    /// <summary>從接收端核對實際送出的標頭，涵蓋用戶端預設值與個別請求設定。</summary>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Down)
            throw new HttpRequestException(HttpRequestError.ConnectionError);
        string? Header(string name) => request.Headers.TryGetValues(name, out var values) ? string.Join(',', values) : null;
        Requests.Add($"{request.Method} {request.RequestUri}|{Header("CF-Access-Client-Id")}|{Header("CF-Access-Client-Secret")}");
        UserAgents.Add(request.Headers.UserAgent.ToString());
        Assert.Contains($"{request.RequestUri!.GetLeftPart(UriPartial.Authority)}|{request.Headers.Authorization}", Accepted);
        var reply = Account;
        if (request.RequestUri.AbsolutePath != "/v1/account")
        {
            Assert.Equal("POST /", $"{request.Method} {request.RequestUri.PathAndQuery}");
            var text = await request.Content!.ReadAsStringAsync(cancellationToken);
            Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(text), 1, 8192); // ntfy 的 JSON 上限，超過回 413
            var body = JsonNode.Parse(text)!.AsObject();
            Assert.Equal(["message", "sequence_id", "title", "topic"], body.Select(p => p.Key).Order());
            Received.Add(body);
            reply = new JsonObject { ["id"] = $"msg{Received.Count}", ["event"] = "message", ["topic"] = (string)body["topic"]! }.ToJsonString();
        }
        else
            Assert.Equal(HttpMethod.Get, request.Method);
        if (During is { } action)
            await action();
        if (Hang)
            await Task.Delay(Timeout.Infinite, cancellationToken);
        if (LoseResponse)
            throw new HttpRequestException(HttpRequestError.ResponseEnded);
        return new HttpResponseMessage(Status) { Content = new StringContent(Body ?? reply) };
    }

    /// <summary>服務重新啟動時會釋放處理器，但測試仍要沿用同一個，因此不釋放。</summary>
    protected override void Dispose(bool disposing) { }
}
