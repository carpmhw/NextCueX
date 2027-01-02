namespace NextCueX.Core;

/// <summary>Client 證明身分的方式。建立後固定，兩種並存時無法單獨撤銷其中一種。</summary>
public enum ClientAuth { Bearer, Cloudflare }

public enum ClientAccess { ReadOnly, ReadWrite }

/// <summary>可由管理員設定的內容。經 ClientRules.Check 後，必填欄位都已有值。</summary>
public sealed record ClientSettings(string? Name, ClientAuth? Auth, ClientAccess? Access = null, string? Audience = null, string? Email = null,
    string? Purpose = null, string? Device = null);

/// <summary>可存取待辦的客戶端。只保存 token 的雜湊，歷程中的名稱是當時的副本，因此改名與刪除都不影響舊紀錄。</summary>
public sealed class Client
{
    public int Id { get; private set; }
    public string Name { get; private set; } = "";

    /// <summary>不分大小寫的名稱，供資料庫維持唯一。SQLite 內建的比對只處理英文字母。</summary>
    public string NameKey { get; private set; } = "";

    public ClientAuth Auth { get; private set; }
    public ClientAccess Access { get; private set; }
    public bool Enabled { get; private set; } = true;
    public string? TokenHash { get; private set; }
    public string? Audience { get; private set; }
    public string? Email { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }

    /// <summary>首次建立 Bearer 的時間。CreatedAtUtc 可能只是匯入的時間，因此另外記錄，無從得知時留空。</summary>
    public DateTime? BearerCreatedAtUtc { get; private set; }

    /// <summary>最近一次重設 token 的時間。</summary>
    public DateTime? RotatedAtUtc { get; private set; }

    /// <summary>目前 token 的期限，留空為無期限。到期當下即失效。</summary>
    public DateTime? ExpiresAtUtc { get; private set; }

    /// <summary>管理員的備註，只供後台查閱，不可寫入紀錄或日誌。</summary>
    public string? Purpose { get; private set; }

    public string? Device { get; private set; }

    /// <summary>最近一次通過授權的請求，由儲存層直接更新，不改變版本。</summary>
    public DateTime? LastAccessAtUtc { get; private set; }

    public int Version { get; private set; }

    // 建立啟用中的 Client。settings 須先通過 ClientRules.Check。
    // issuedAtUtc 只在這次產生 token 時提供，匯入的 token 早已存在，不可當成現在建立。
    public static Client Create(ClientSettings settings, string? tokenHash, DateTime nowUtc, DateTime? issuedAtUtc = null, DateTime? expiresAtUtc = null)
    {
        var client = new Client
        {
            Auth = settings.Auth!.Value, TokenHash = tokenHash, CreatedAtUtc = nowUtc, BearerCreatedAtUtc = issuedAtUtc, ExpiresAtUtc = expiresAtUtc,
        };
        client.Apply(settings);
        return client;
    }

    // 套用已驗證的設定。驗證方式不在此變更。
    public void Apply(ClientSettings settings)
    {
        Name = settings.Name!;
        NameKey = Key(Name);
        Access = settings.Access ?? ClientAccess.ReadOnly;
        (Audience, Email) = (settings.Audience, settings.Email);
        (Purpose, Device) = (settings.Purpose, settings.Device);
        Version++;
    }

    // 啟用或停用，保留原有權限與憑證。
    public void SetEnabled(bool enabled)
    {
        Enabled = enabled;
        Version++;
    }

    // 換上新 token 與它的期限，舊值隨即失效。不改變啟停狀態，停用中的 Client 不會因此恢復存取。
    public void ReplaceToken(string hash, DateTime nowUtc, DateTime? expiresAtUtc)
    {
        (TokenHash, RotatedAtUtc, ExpiresAtUtc) = (hash, nowUtc, expiresAtUtc);
        Version++;
    }

    // token 是否已到期，到期當下即算。
    public bool IsExpired(DateTime nowUtc) => ExpiresAtUtc <= nowUtc;

    // 名稱的比對用形式。
    public static string Key(string name) => name.ToUpperInvariant();
}
