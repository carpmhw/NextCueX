using System.Net;
using NextCueX.Core;

namespace NextCueX.Tests;

/// <summary>通知設定的更新規則。憑證以可辨識的假密文代替，核對保留、替換與清除。</summary>
public class NotificationRulesTests
{
    const string Https = "https://ntfy.example.com";

    sealed class FakeProtector : ICredentialProtector
    {
        public string Protect(string field, string destination, string value) => $"{field}@{destination}#{value}";
        public string Unprotect(string field, string destination, string value) =>
            value.StartsWith($"{field}@{destination}#") ? value[(value.IndexOf('#') + 1)..] : throw new InvalidOperationException("用途不符");
    }

    static readonly FakeProtector Protector = new();

    /// <summary>更新設定，未指定的欄位沿用目前的內容。</summary>
    static void Apply(NotificationChannel channel, bool? enabled = null, string? url = null, string? topic = null, string? token = null,
        bool? access = null, string? id = null, string? secret = null) =>
        channel.Apply(new(null, null, enabled, url, topic, token, access, id, secret), Protector);

    /// <summary>核對更新被拒絕、錯誤代碼相符，且原設定不變。</summary>
    static void Rejects(string code, NotificationChannel channel, Action<NotificationChannel> change)
    {
        string State() => System.Text.Json.JsonSerializer.Serialize(channel);
        var before = State();
        Assert.Equal(code, Assert.Throws<TodoException>(() => change(channel)).Code);
        Assert.Equal(before, State());
    }

    static NotificationChannel Direct()
    {
        var channel = new NotificationChannel();
        Apply(channel, true, "http://ntfy", "todo", "tk_1");
        return channel;
    }

    static NotificationChannel WithAccess()
    {
        var channel = new NotificationChannel();
        Apply(channel, true, Https, "todo", "tk_1", true, "id.access", "secret-1");
        return channel;
    }

    [Theory]
    [InlineData("http://ntfy", "http://ntfy")]
    [InlineData(" http://NTFY:80/ ", "http://ntfy")]
    [InlineData("http://192.168.1.10:5183/", "http://192.168.1.10:5183")]
    [InlineData("http://127.0.0.1:9", "http://127.0.0.1:9")]
    [InlineData("http://[fd00::1]:8080", "http://[fd00::1]:8080")]
    [InlineData("HTTPS://Ntfy.Example.com:443", Https)]
    [InlineData("https://203.0.113.5:8443", "https://203.0.113.5:8443")]
    public void 網址整理成根網址(string input, string expected)
    {
        var channel = new NotificationChannel();
        Apply(channel, false, input, "todo", "tk_1");
        Assert.Equal((expected, false, 1), (channel.Url, channel.Enabled, channel.Version));
    }

    [Theory]
    [InlineData("")]
    [InlineData("ntfy")]
    [InlineData("ftp://ntfy")]
    [InlineData("http://ntfy/todo")]
    [InlineData("http://ntfy?x=1")]
    [InlineData("http://ntfy/?")]
    [InlineData("http://ntfy/#")]
    [InlineData("https://user:pass@ntfy.example.com")]
    [InlineData("https://@ntfy.example.com")]
    [InlineData("https://ntfy.example.com\\todo")]
    [InlineData("https://ntfy.exa\tmple.com")]
    [InlineData("http://8.8.8.8")]
    [InlineData("http://169.254.169.254")]
    [InlineData("http://[2001:db8::1]")]
    [InlineData("http://[fe80::1]")]
    [InlineData("http://[::ffff:8.8.8.8]")]
    public void 不安全或不是根網址時拒絕(string url) =>
        Rejects("NOTIFY_URL_INVALID", new(), channel => Apply(channel, true, url, "todo", "tk_1"));

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.18.0.2", true)]
    [InlineData("192.168.1.10", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("fd00::1", true)]
    [InlineData("::ffff:192.168.1.10", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("fe80::1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::ffff:8.8.8.8", false)]
    public void HTTP_只信任內網與回環位址(string address, bool trusted) =>
        Assert.Equal(trusted, NotificationRules.IsTrusted(IPAddress.Parse(address)));

    [Theory]
    [InlineData("")]
    [InlineData("待辦")]
    [InlineData("a/b")]
    [InlineData("todo\n")]
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345")]
    public void Topic_不符規則時拒絕(string topic) =>
        Rejects("NOTIFY_TOPIC_INVALID", Direct(), channel => Apply(channel, topic: topic));

    [Theory]
    [InlineData("tk 1")]
    [InlineData("tk\r\nX-Evil: 1")]
    [InlineData("••••••••")]
    [InlineData("********")]
    [InlineData("密碼")]
    public void 憑證不可含無法放入標頭的內容或遮罩文字(string value)
    {
        Rejects("NOTIFY_TOKEN_INVALID", Direct(), channel => Apply(channel, token: value));
        Rejects("NOTIFY_CLIENT_ID_INVALID", WithAccess(), channel => Apply(channel, id: value, secret: "s"));
        Rejects("NOTIFY_CLIENT_SECRET_INVALID", WithAccess(), channel => Apply(channel, secret: value));
    }

    [Fact]
    public void 首次設定必須完整_即使先停用()
    {
        Rejects("NOTIFY_URL_INVALID", new(), channel => Apply(channel, false, topic: "todo", token: "tk_1"));
        Rejects("NOTIFY_TOPIC_INVALID", new(), channel => Apply(channel, false, "http://ntfy", token: "tk_1"));
        Rejects("NOTIFY_TOKEN_INVALID", new(), channel => Apply(channel, false, "http://ntfy", "todo", " "));
    }

    [Fact]
    public void 啟用_Access_須使用_HTTPS_並同時提供兩個憑證()
    {
        Rejects("NOTIFY_URL_INVALID", Direct(), channel => Apply(channel, access: true, id: "i", secret: "s"));
        var channel = new NotificationChannel();
        Apply(channel, true, Https, "todo", "tk_1");
        Rejects("NOTIFY_CLIENT_ID_INVALID", channel, c => Apply(c, access: true));
        Rejects("NOTIFY_CLIENT_ID_INVALID", channel, c => Apply(c, access: true, secret: "s"));
        Rejects("NOTIFY_CLIENT_SECRET_INVALID", channel, c => Apply(c, access: true, id: "i"));
        Rejects("NOTIFY_CLIENT_ID_INVALID", channel, c => Apply(c, id: "i", secret: "s")); // 未啟用時不可夾帶
        Apply(channel, access: true, id: "i", secret: "s");
        Assert.Equal(new(Https, "todo", "tk_1", "i", "s"), channel.Open(Protector));
    }

    [Fact]
    public void 同一目的地未提供的憑證保留原值_換_Client_ID_須同時換_Secret()
    {
        var channel = WithAccess();
        Apply(channel, topic: "other", token: "", id: "", secret: "");
        Assert.Equal(new(Https, "other", "tk_1", "id.access", "secret-1"), channel.Open(Protector));
        Apply(channel, secret: "secret-2");
        Apply(channel, token: "tk_2");
        Assert.Equal(new(Https, "other", "tk_2", "id.access", "secret-2"), channel.Open(Protector));
        Rejects("NOTIFY_CLIENT_SECRET_INVALID", channel, c => Apply(c, id: "new.access"));
        Apply(channel, url: Https + ":443/", id: "new.access", secret: "secret-3");
        Assert.Equal(new(Https, "other", "tk_2", "new.access", "secret-3"), channel.Open(Protector));
        Assert.Equal(5, channel.Version);
        Rejects("VALIDATION_FAILED", channel, c => Apply(c)); // 沒有變更
    }

    [Theory]
    [InlineData("https://other.example.com")]
    [InlineData("https://ntfy.example.com:8443")]
    public void 目的地改變時須重填全部憑證(string url)
    {
        var channel = WithAccess();
        Rejects("NOTIFY_TOKEN_INVALID", channel, c => Apply(c, url: url));
        Rejects("NOTIFY_CLIENT_ID_INVALID", channel, c => Apply(c, url: url, token: "tk_2"));
        Rejects("NOTIFY_CLIENT_SECRET_INVALID", channel, c => Apply(c, url: url, token: "tk_2", id: "i"));
        Apply(channel, url: url, token: "tk_2", id: "i", secret: "s");
        Assert.Equal(new(url, "todo", "tk_2", "i", "s"), channel.Open(Protector));
    }

    [Fact]
    public void 只改協定也視為不同目的地()
    {
        var channel = new NotificationChannel();
        Apply(channel, true, "https://ntfy", "todo", "tk_1");
        Rejects("NOTIFY_TOKEN_INVALID", channel, c => Apply(c, url: "http://ntfy"));
    }

    [Fact]
    public void 停用_Access_清除兩個憑證_停用通知則保留全部設定()
    {
        var channel = WithAccess();
        Apply(channel, enabled: false);
        Assert.Equal(new(Https, "todo", "tk_1", "id.access", "secret-1"), channel.Open(Protector));
        Apply(channel, access: false);
        Assert.Null(channel.AccessClientId);
        Assert.Null(channel.AccessClientSecret);
        Assert.Equal(new(Https, "todo", "tk_1", null, null), channel.Open(Protector));
        Rejects("NOTIFY_CLIENT_ID_INVALID", channel, c => Apply(c, access: true)); // 重新啟用不可沿用舊值
    }

    [Fact]
    public void 變更摘要不含憑證()
    {
        var channel = new NotificationChannel();
        var summary = channel.Apply(new(null, null, true, Https, "todo", "tk_1", true, "id.access", "secret-1"), Protector)
            + channel.Apply(new(null, null, false, null, null, "tk_2", null, "id2.access", "secret-2"), Protector)
            + channel.Apply(new(null, null, null, null, null, null, false), Protector);
        Assert.Contains("版本 3", summary);
        foreach (var secret in new[] { "tk_", ".access", "secret-" })
            Assert.DoesNotContain(secret, summary);
    }
}
