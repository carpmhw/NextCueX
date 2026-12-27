using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using NextCueX.Host;

namespace NextCueX.Tests;

/// <summary>沒有自備憑證時，後台自動產生、沿用與更新自簽憑證。</summary>
public sealed class AdminCertificateTests : IDisposable
{
    readonly string _directory = Directory.CreateTempSubdirectory("nextcuex-test-").FullName;
    readonly TestClock _clock = new();

    string KeyPath => Path.Combine(_directory, "keys");
    string File => Path.Combine(KeyPath, "admin.pem");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    /// <summary>以指定網域讀取後台設定，憑證與私鑰都留空，與部署設定沒有填寫時相同。</summary>
    AdminPortal Read(string host = "192.168.1.10") => AdminPortal.Read(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["NextCueX:Admin:Host"] = host, ["NextCueX:Admin:AllowedSources"] = "192.168.1.0/24",
        ["NextCueX:Admin:CertificateFile"] = "", ["NextCueX:Admin:KeyFile"] = "",
    }).Build(), KeyPath, _clock)!;

    [Theory]
    [InlineData("192.168.1.10", "192.168.1.10")]
    [InlineData("nas.test", "nas.test")]
    [InlineData("NAS.test", "nas.test")]
    [InlineData("書房.test", "xn--7ouz8h.test")]
    public void 未設定憑證時產生名稱相符的憑證_之後沿用(string host, string name)
    {
        var first = Read(host);
        Assert.Equal("第一次使用", first.Renewal);
        Assert.True(first.Certificate.MatchesHostname(name));
        Assert.False(first.Certificate.MatchesHostname("other.test"));
        Assert.True(first.Certificate.HasPrivateKey);

        var second = Read(host);
        Assert.Null(second.Renewal);
        Assert.Equal(first.Certificate.Thumbprint, second.Certificate.Thumbprint);
    }

    [Fact]
    public void 憑證只能用於伺服器_效期符合裝置上限_私鑰只有服務可讀取()
    {
        var certificate = Read().Certificate;
        Assert.Equal(TimeSpan.FromDays(825), certificate.NotAfter - certificate.NotBefore);
        Assert.True(certificate.NotBefore.ToUniversalTime() < _clock.GetUtcNow());
        Assert.False(certificate.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority);
        Assert.Equal("1.3.6.1.5.5.7.3.1", certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages.Cast<Oid>().Single().Value);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, System.IO.File.GetUnixFileMode(File));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, System.IO.File.GetUnixFileMode(KeyPath));
        Assert.Equal([File], Directory.GetFiles(KeyPath)); // 不留下暫存檔
    }

    [Fact]
    public void 三十天內到期時更新_尚未接近時沿用()
    {
        var first = Read().Certificate;
        _clock.Now = _clock.Now.AddDays(794);
        Assert.Equal(first.Thumbprint, Read().Certificate.Thumbprint);
        _clock.Now = _clock.Now.AddDays(1);
        var renewed = Read();
        Assert.Equal("即將到期", renewed.Renewal);
        Assert.NotEqual(first.Thumbprint, renewed.Certificate.Thumbprint);
        Assert.True(renewed.Certificate.NotAfter.ToUniversalTime() > _clock.GetUtcNow().AddDays(800));
    }

    [Fact]
    public void 網域或位址變更時更新()
    {
        Read();
        var renewed = Read("192.168.1.20");
        Assert.Equal("網域或位址已變更", renewed.Renewal);
        Assert.True(renewed.Certificate.MatchesHostname("192.168.1.20"));
        Assert.False(renewed.Certificate.MatchesHostname("192.168.1.10"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("不是憑證")]
    [InlineData("只有憑證")]
    public void 檔案損毀時更新(string content)
    {
        var first = Read().Certificate;
        System.IO.File.WriteAllText(File, content == "只有憑證" ? first.ExportCertificatePem() : content);
        var renewed = Read();
        Assert.Equal("檔案損毀", renewed.Renewal);
        Assert.NotEqual(first.Thumbprint, renewed.Certificate.Thumbprint);
        Assert.Null(Read().Renewal);
    }

    [Fact]
    public void 無法寫入金鑰目錄時拒絕啟動並指出位置()
    {
        Directory.CreateDirectory(KeyPath, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Assert.Contains(KeyPath, Assert.Throws<InvalidOperationException>(() => Read()).Message);
    }

    [Fact]
    public async Task 以自動產生的憑證提供後台_日誌列出指紋但不含私鑰()
    {
        using var app = Generated();
        var certificate = await Served(app);
        Assert.True(certificate.MatchesHostname(TestApp.PageHost));
        Assert.Equal(HttpStatusCode.OK, (await app.Browser().GetAsync("/admin/")).StatusCode);
        Assert.Contains("已自動產生後台憑證，原因：第一次使用", app.Logs.Text);
        Assert.Contains(certificate.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant(), app.Logs.Text);
        var pem = await System.IO.File.ReadAllLinesAsync(Path.Combine(app.KeyPath, "admin.pem"));
        Assert.Contains("-----BEGIN PRIVATE KEY-----", pem);
        Assert.All(pem.Where(line => line.Length > 0), line => Assert.DoesNotContain(line, app.Logs.Text));

        app.Restart();
        Assert.Equal(certificate.Thumbprint, (await Served(app)).Thumbprint);
    }

    [Fact]
    public async Task 憑證損毀後更新不影響通知憑證()
    {
        using var app = Generated();
        await app.Configure(url: "http://ntfy", topic: "todo", token: FakeNtfy.Token);
        var before = (await Served(app)).Thumbprint;
        await System.IO.File.WriteAllTextAsync(Path.Combine(app.KeyPath, "admin.pem"), "");
        app.Restart(); // 通知憑證無法解密時會拒絕啟動
        Assert.NotEqual(before, (await Served(app)).Thumbprint);
        Assert.True((await app.Configure(enabled: true)).Enabled);
    }

    [Fact]
    public void 自備憑證或未啟用後台時不產生憑證()
    {
        using var own = TestApp.ForAdmin();
        Assert.False(System.IO.File.Exists(Path.Combine(own.KeyPath, "admin.pem")));
        Assert.Contains("後台憑證的 SHA-256 指紋", own.Logs.Text);
        using var off = new TestApp();
        Assert.False(System.IO.File.Exists(Path.Combine(off.KeyPath, "admin.pem")));
    }

    /// <summary>啟用後台但不設定憑證。</summary>
    static TestApp Generated()
    {
        var app = TestApp.ForAdmin();
        app.Settings = [.. app.Settings, ("NextCueX:Admin:CertificateFile", ""), ("NextCueX:Admin:KeyFile", "")];
        app.Restart();
        return app;
    }

    /// <summary>取得後台在 TLS 交握時實際送出的憑證。</summary>
    static async Task<X509Certificate2> Served(TestApp app)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, new Uri(app.AdminUrl).Port);
        await using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
        await tls.AuthenticateAsClientAsync(TestApp.PageHost);
        return X509CertificateLoader.LoadCertificate(tls.RemoteCertificate!.GetRawCertData());
    }
}
