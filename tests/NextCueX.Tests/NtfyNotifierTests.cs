using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using NextCueX.Core;
using NextCueX.Infrastructure;

namespace NextCueX.Tests;

/// <summary>發送端的標頭、判讀與連線限制。連線限制以實際的處理器連到本機假服務，不使用替身。</summary>
public class NtfyNotifierTests
{
    const string Https = "https://ntfy.example.com";
    static readonly NotificationTarget Direct = new("http://ntfy", "todo", FakeNtfy.Token, null, null);
    static readonly NotificationTarget Public = Direct with { Url = Https };
    static readonly NotificationTarget Access = Public with { AccessClientId = "id.access", AccessClientSecret = "secret-1" };

    /// <summary>以替身收發，接受測試用的兩個目的地。</summary>
    static (NtfyNotifier Notifier, FakeNtfy Ntfy) Fake()
    {
        var ntfy = new FakeNtfy();
        ntfy.Accepted.Add($"{Https}|Bearer {FakeNtfy.Token}");
        return (new(new HttpClient(ntfy), new TestClock()), ntfy);
    }

    /// <summary>以正式的處理器連線。</summary>
    static NtfyNotifier Real() => new(new HttpClient(NtfyNotifier.CreateHandler()), TimeProvider.System);

    static async Task<(SendOutcome Outcome, string? Error)> Send(NtfyNotifier notifier, NotificationTarget target)
    {
        var (outcome, _, error) = await notifier.SendAsync(target, "reminder-1-v1", "待辦提醒", "備份", default);
        return (outcome, error);
    }

    [Fact]
    public async Task 三種連線方式各自帶入正確的標頭_切換後不殘留()
    {
        var (notifier, ntfy) = Fake();
        foreach (var target in new[] { Direct, Access, Public, Direct })
        {
            Assert.Equal((SendOutcome.Sent, null), await Send(notifier, target));
            Assert.Equal(NotificationTestOutcome.Succeeded, await notifier.CheckAccountAsync(target));
        }
        Assert.Equal(
        [
            "POST http://ntfy/||", "GET http://ntfy/v1/account||",
            $"POST {Https}/|id.access|secret-1", $"GET {Https}/v1/account|id.access|secret-1",
            $"POST {Https}/||", $"GET {Https}/v1/account||",
            "POST http://ntfy/||", "GET http://ntfy/v1/account||",
        ], ntfy.Requests);
    }

    [Theory]
    [InlineData("<html>登入</html>")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"id":"","event":"message","topic":"todo"}""")]
    [InlineData("""{"id":7,"event":"message","topic":"todo"}""")]
    [InlineData("""{"id":"a","event":"open","topic":"todo"}""")]
    [InlineData("""{"id":"a","event":"message","topic":"other"}""")]
    public async Task 收到_2xx_但不是_ntfy_的訊息時視為結果未知(string body)
    {
        var (notifier, ntfy) = Fake();
        ntfy.Body = body;
        Assert.Equal(SendOutcome.Unknown, (await Send(notifier, Direct)).Outcome);
        Assert.Equal(NotificationTestOutcome.Unknown, await notifier.PublishTestAsync(Direct));
    }

    [Fact]
    public async Task 過大的回應不會全部讀入_視為結果未知()
    {
        var (notifier, ntfy) = Fake();
        ntfy.Body = new string(' ', 100_000) + """{"id":"a","event":"message","topic":"todo"}""";
        Assert.Equal(SendOutcome.Unknown, (await Send(notifier, Direct)).Outcome);
    }

    [Theory]
    [InlineData("""{"username":"*","role":"anonymous"}""", NotificationTestOutcome.Anonymous)]
    [InlineData("""{"username":"nextcuex","role":"admin"}""", NotificationTestOutcome.Succeeded)]
    [InlineData("""{"healthy":true}""", NotificationTestOutcome.Unknown)]
    [InlineData("""{"username":"nextcuex"}""", NotificationTestOutcome.Unknown)]
    [InlineData("<html>登入</html>", NotificationTestOutcome.Unknown)]
    public async Task 連線測試只認可非匿名的_ntfy_帳號(string account, NotificationTestOutcome expected)
    {
        var (notifier, ntfy) = Fake();
        ntfy.Account = account;
        Assert.Equal(expected, await notifier.CheckAccountAsync(Access));
        Assert.Empty(ntfy.Received);
    }

    [Theory]
    [InlineData(401, SendOutcome.NotSent, NotificationTestOutcome.Rejected)]
    [InlineData(403, SendOutcome.NotSent, NotificationTestOutcome.Rejected)]
    [InlineData(302, SendOutcome.NotSent, NotificationTestOutcome.Redirected)]
    [InlineData(500, SendOutcome.NotSent, NotificationTestOutcome.Failed)]
    [InlineData(502, SendOutcome.Unknown, NotificationTestOutcome.Unknown)]
    [InlineData(504, SendOutcome.Unknown, NotificationTestOutcome.Unknown)]
    [InlineData(524, SendOutcome.Unknown, NotificationTestOutcome.Unknown)]
    public async Task 依狀態碼判讀(int status, SendOutcome sent, NotificationTestOutcome tested)
    {
        var (notifier, ntfy) = Fake();
        ntfy.Status = (HttpStatusCode)status;
        Assert.Equal((sent, $"HTTP {status}"), await Send(notifier, Access));
        Assert.Equal(tested, await notifier.PublishTestAsync(Access));
        Assert.Equal(tested, await notifier.CheckAccountAsync(Access));
    }

    [Fact]
    public async Task 不支援帳號查詢_無法連線與中斷()
    {
        var (notifier, ntfy) = Fake();
        ntfy.Status = HttpStatusCode.NotFound;
        Assert.Equal(NotificationTestOutcome.Unknown, await notifier.CheckAccountAsync(Direct));
        (ntfy.Status, ntfy.LoseResponse) = (HttpStatusCode.OK, true);
        Assert.Equal(NotificationTestOutcome.Unknown, await notifier.PublishTestAsync(Direct));
        ntfy.Down = true;
        Assert.Equal(NotificationTestOutcome.Unreachable, await notifier.PublishTestAsync(Direct));
        Assert.Equal(NotificationTestOutcome.Unreachable, await notifier.CheckAccountAsync(Direct));
    }

    [Fact]
    public async Task 測試通知為固定內容且每次使用新的序號()
    {
        var (notifier, ntfy) = Fake();
        await notifier.PublishTestAsync(Direct);
        await notifier.PublishTestAsync(Direct);
        Assert.Single(ntfy.Messages.Distinct());
        Assert.All(ntfy.Keys, key => Assert.Matches("^test-[0-9a-f]{32}$", key));
        Assert.Equal(2, ntfy.Keys.Distinct().Count());
    }

    /// <summary>接受連線並以固定內容回應，回傳收到的請求數。</summary>
    sealed class LocalServer : IDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public List<string> Requests { get; } = [];

        public LocalServer(string response, X509Certificate2? certificate = null)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    try
                    {
                        Stream stream = client.GetStream();
                        if (certificate is not null)
                        {
                            var tls = new SslStream(stream);
                            await tls.AuthenticateAsServerAsync(certificate);
                            stream = tls;
                        }
                        var buffer = new byte[8192];
                        var read = await stream.ReadAsync(buffer);
                        if (read > 0)
                            Requests.Add(Encoding.UTF8.GetString(buffer, 0, read));
                        await stream.WriteAsync(Encoding.UTF8.GetBytes(response));
                    }
                    catch (Exception error) when (error is IOException or System.Security.Authentication.AuthenticationException)
                    {
                        // 客戶端拒絕憑證而中斷，正是要測試的情況
                    }
                }
            });
        }

        public void Dispose() => _listener.Dispose();
    }

    [Fact]
    public async Task 不跟隨轉址_也不保留_Cookie()
    {
        using var elsewhere = new LocalServer("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
        using var server = new LocalServer($"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{elsewhere.Port}/\r\nSet-Cookie: CF_Authorization=abc\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        var (notifier, target) = (Real(), Direct with { Url = $"http://localhost:{server.Port}" });
        Assert.Equal((SendOutcome.NotSent, "HTTP 302"), await Send(notifier, target));
        Assert.Equal(NotificationTestOutcome.Redirected, await notifier.PublishTestAsync(target));
        Assert.Equal(2, server.Requests.Count);
        Assert.DoesNotContain("Cookie", string.Concat(server.Requests));
        Assert.Empty(elsewhere.Requests);
    }

    [Fact]
    public async Task 憑證無法驗證時不送出內容()
    {
        using var rsa = RSA.Create(2048);
        using var signed = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var server = new LocalServer("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n", signed);
        Assert.Equal((SendOutcome.NotSent, "無法連線"), await Send(Real(), Access with { Url = $"https://localhost:{server.Port}" }));
        Assert.Empty(server.Requests);
    }

    [Theory]
    [InlineData("http://8.8.8.8")]
    [InlineData("http://169.254.169.254")]
    [InlineData("http://0.0.0.0")]
    public async Task HTTP_連線時再次檢查實際位址(string url)
    {
        // 略過設定時的檢查，模擬網域解析到外部位址。連線前就拒絕，因此不會真的連出去。
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var result = await Real().SendAsync(Direct with { Url = url }, "k", "t", "m", limit.Token);
        Assert.Equal((SendOutcome.NotSent, (SendFailure?)SendFailure.Connection, (string?)"無法連線"), result);
    }

    [Fact]
    public async Task 不使用環境變數指定的代理()
    {
        using var proxy = new LocalServer("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
        using var handler = NtfyNotifier.CreateHandler();
        handler.Proxy = new WebProxy($"http://127.0.0.1:{proxy.Port}");
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var closed = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var result = await Send(new(new HttpClient(handler), TimeProvider.System), Direct with { Url = $"http://127.0.0.1:{closed}" });
        Assert.Equal((SendOutcome.NotSent, "無法連線"), result);
        Assert.Empty(proxy.Requests);
    }
}
