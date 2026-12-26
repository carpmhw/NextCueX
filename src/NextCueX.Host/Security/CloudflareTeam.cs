using System.Text.RegularExpressions;

namespace NextCueX.Host;

/// <summary>可信任的 Cloudflare 團隊，屬於部署設定，不可由後台變更。</summary>
public sealed partial class CloudflareTeam
{
    /// <summary>團隊網域，null 代表未啟用 Cloudflare 登入。</summary>
    public string? Domain { get; }

    // 限定網域，避免填錯時信任其他人簽發的憑證。
    public CloudflareTeam(IConfiguration configuration)
    {
        if (configuration["NextCueX:CloudflareTeam"]?.Trim() is not { Length: > 0 } domain)
            return;
        Domain = DomainPattern().IsMatch(domain) ? domain
            : throw new InvalidOperationException("NextCueX:CloudflareTeam 設定有誤：須為 <團隊名稱>.cloudflareaccess.com。");
    }

    [GeneratedRegex(@"^[a-z0-9-]+\.cloudflareaccess\.com\z")]
    private static partial Regex DomainPattern();
}
