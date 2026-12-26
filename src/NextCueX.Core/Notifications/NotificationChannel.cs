namespace NextCueX.Core;

/// <summary>一次連線使用的完整設定，含憑證原值，只在送出前短暫存在。沒有啟用 Access 時後兩項為 null。</summary>
public sealed record NotificationTarget(string Url, string Topic, string Token, string? AccessClientId, string? AccessClientSecret);

/// <summary>唯一的通知目的地。三項憑證都是密文，且綁定當時的目的地，無法用於其他主機。</summary>
public sealed class NotificationChannel
{
    public int Id { get; private set; } = 1;
    public bool Enabled { get; private set; }

    /// <summary>整理過的根網址，null 代表從未設定。</summary>
    public string? Url { get; private set; }

    public string? Topic { get; private set; }
    public string? Token { get; private set; }
    public bool AccessEnabled { get; private set; }
    public string? AccessClientId { get; private set; }
    public string? AccessClientSecret { get; private set; }
    public int Version { get; private set; }

    // 套用變更並回傳不含憑證的摘要。未提供的欄位維持原值，但目的地改變時須重填憑證，舊值不可送往新的主機。
    // 全部檢查與加密都成功後才修改，失敗時原設定不變。
    public string Apply(UpdateNotifications command, ICredentialProtector protector)
    {
        var url = NotificationRules.CheckUrl(command.Url ?? Url);
        var topic = NotificationRules.CheckTopic(command.Topic ?? Topic);
        var token = NotificationRules.CheckCredential(command.Token, "NOTIFY_TOKEN_INVALID", "token");
        var clientId = NotificationRules.CheckCredential(command.AccessClientId, "NOTIFY_CLIENT_ID_INVALID", "accessClientId");
        var clientSecret = NotificationRules.CheckCredential(command.AccessClientSecret, "NOTIFY_CLIENT_SECRET_INVALID", "accessClientSecret");
        var (enabled, access) = (command.Enabled ?? Enabled, command.AccessEnabled ?? AccessEnabled);
        var moved = url != Url;

        if (token is null && (moved || Token is null))
            throw NotificationRules.Invalid("NOTIFY_TOKEN_INVALID", "首次設定或更換伺服器時，須填寫該伺服器的 token。");
        if (access)
        {
            if (!url.StartsWith("https://", StringComparison.Ordinal))
                throw NotificationRules.Invalid("NOTIFY_URL_INVALID", "啟用 Cloudflare Access 時，url 須使用 https。");
            if (clientId is null && (moved || AccessClientId is null))
                throw NotificationRules.Invalid("NOTIFY_CLIENT_ID_INVALID", "啟用 Cloudflare Access 或更換伺服器時，須填寫 accessClientId。");
            if (clientSecret is null && (clientId is not null || AccessClientSecret is null))
                throw NotificationRules.Invalid("NOTIFY_CLIENT_SECRET_INVALID", "更換 accessClientId 時，須同時填寫對應的 accessClientSecret。");
        }
        else if ((clientId ?? clientSecret) is not null)
            throw NotificationRules.Invalid("NOTIFY_CLIENT_ID_INVALID", "未啟用 Cloudflare Access 時，不可提供 accessClientId 與 accessClientSecret。");

        string[] changes =
        [
            .. enabled != Enabled ? [enabled ? "啟用通知" : "停用通知"] : Array.Empty<string>(),
            .. moved ? ["網址已更換"] : Array.Empty<string>(),
            .. topic != Topic ? ["Topic 已更換"] : Array.Empty<string>(),
            .. token is not null ? ["Token 已更換"] : Array.Empty<string>(),
            .. access != AccessEnabled ? [access ? "啟用 Access" : "停用 Access 並清除憑證"] : Array.Empty<string>(),
            .. clientId is not null ? ["Client ID 已更換"] : Array.Empty<string>(),
            .. clientSecret is not null ? ["Client Secret 已更換"] : Array.Empty<string>(),
        ];
        if (changes.Length == 0)
            throw TodoException.Invalid("沒有任何變更。");

        var protectedToken = token is null ? Token : protector.Protect(nameof(Token), url, token);
        var protectedId = !access ? null : clientId is null ? AccessClientId : protector.Protect(nameof(AccessClientId), url, clientId);
        var protectedSecret = !access ? null : clientSecret is null ? AccessClientSecret : protector.Protect(nameof(AccessClientSecret), url, clientSecret);

        (Enabled, Url, Topic, Token) = (enabled, url, topic, protectedToken);
        (AccessEnabled, AccessClientId, AccessClientSecret) = (access, protectedId, protectedSecret);
        Version++;
        return $"版本 {Version}；{string.Join('；', changes)}";
    }

    // 清除憑證並停用，供金鑰永久遺失時恢復啟動，因此不可解密或加密。
    // 保留網址、Topic 與 Access 開關，重填時才不會忘記目的地需要經過 Access。
    public string Reset()
    {
        (Enabled, Token, AccessClientId, AccessClientSecret) = (false, null, null, null);
        Version++;
        return $"版本 {Version}；停用通知並清除憑證";
    }

    // 解密成可用的設定，從未設定或憑證已清除時回傳 null。不檢查是否啟用，停用時仍須能測試與核對金鑰。
    public NotificationTarget? Open(ICredentialProtector protector) => Url is null || Token is null ? null
        : new(Url, Topic!, protector.Unprotect(nameof(Token), Url, Token),
            AccessClientId is null ? null : protector.Unprotect(nameof(AccessClientId), Url, AccessClientId),
            AccessClientSecret is null ? null : protector.Unprotect(nameof(AccessClientSecret), Url, AccessClientSecret));
}
