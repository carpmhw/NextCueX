using NextCueX.Core;

namespace NextCueX.Tests;

/// <summary>Client 設定的共用規則。後台異動與一次性移轉都經過這裡。</summary>
public class ClientRulesTests
{
    static readonly DateTime Now = new(2026, 12, 22, 1, 0, 0, DateTimeKind.Utc);

    static readonly Client[] Existing =
    [
        Client.Create(new("ChatGPT", ClientAuth.Cloudflare, ClientAccess.ReadWrite, "aud-1", "me@example.com"), null, Now),
        Client.Create(new("手機", ClientAuth.Bearer), ClientToken.Hash("secret-phone"), Now),
    ];

    /// <summary>核對錯誤代碼，並確認訊息指出欄位。</summary>
    static void Rejects(string code, string field, ClientSettings settings, bool loginAvailable = true)
    {
        var error = Assert.Throws<TodoException>(() => ClientRules.Check(settings, Existing, loginAvailable));
        Assert.Equal(code, error.Code);
        Assert.Contains(field, error.Message);
    }

    [Fact]
    public void 去除前後空白_未指定權限時預設唯讀()
    {
        var bearer = ClientRules.Check(new(" 每日摘要 ", ClientAuth.Bearer), Existing, loginAvailable: false);
        Assert.Equal(new ClientSettings("每日摘要", ClientAuth.Bearer, ClientAccess.ReadOnly), bearer);
        var login = ClientRules.Check(new("Claude", ClientAuth.Cloudflare, ClientAccess.ReadWrite, " aud-2 ", " me@example.com "), Existing, loginAvailable: true);
        Assert.Equal(new ClientSettings("Claude", ClientAuth.Cloudflare, ClientAccess.ReadWrite, "aud-2", "me@example.com"), login);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("system")]
    [InlineData("SYSTEM ")]
    public void 名稱不可空白或使用保留字(string? name) => Rejects("CLIENT_NAME_INVALID", "name", new(name, ClientAuth.Bearer));

    [Fact]
    public void 名稱最多_100_字()
    {
        ClientRules.Check(new(new string('名', 100), ClientAuth.Bearer), Existing, true);
        Rejects("CLIENT_NAME_INVALID", "name", new(new string('名', 101), ClientAuth.Bearer));
    }

    [Theory]
    [InlineData("chatgpt")]
    [InlineData(" CHATGPT")]
    public void 名稱忽略大小寫後不可重複(string name) => Rejects("CLIENT_NAME_TAKEN", "name", new(name, ClientAuth.Bearer));

    [Fact]
    public void 驗證方式為必填且不可混用()
    {
        Rejects("CLIENT_AUTH_INVALID", "auth", new("a", null));
        Rejects("CLIENT_AUTH_INVALID", "auth", new("a", ClientAuth.Bearer, Audience: "aud-2"));
        Rejects("CLIENT_AUTH_INVALID", "auth", new("a", ClientAuth.Bearer, Email: "me@example.com"));
    }

    [Fact]
    public void 登入須有團隊_未使用過的_AUD_與信箱()
    {
        Rejects("CLOUDFLARE_TEAM_MISSING", "NextCueX:CloudflareTeam", new("a", ClientAuth.Cloudflare, null, "aud-2", "me@example.com"), loginAvailable: false);
        Rejects("CLIENT_AUDIENCE_INVALID", "audience", new("a", ClientAuth.Cloudflare, null, " ", "me@example.com"));
        Rejects("CLIENT_AUDIENCE_TAKEN", "audience", new("a", ClientAuth.Cloudflare, null, "aud-1", "me@example.com"));
        foreach (var email in new[] { null, " ", "me", "me @example.com", "Me <me@example.com>" })
            Rejects("CLIENT_EMAIL_INVALID", "email", new("a", ClientAuth.Cloudflare, null, "aud-2", email));
    }

    [Fact]
    public void Token_為不重複的高強度亂數_雜湊不含原文()
    {
        var token = ClientToken.New();
        Assert.Matches("^[0-9a-f]{64}$", token);
        Assert.NotEqual(token, ClientToken.New());
        Assert.NotEqual(token, ClientToken.Hash(token));
        Assert.Equal("2BB80D537B1DA3E38BD30361AA855686BDE0EACD7162FEF6A25FE97BF527A25B", ClientToken.Hash("secret"));
    }
}
