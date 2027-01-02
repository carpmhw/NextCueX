namespace NextCueX.Core;

// 與待辦相同，必填欄位也宣告為可空，由 ClientService 回報缺少的欄位。

/// <summary>建立 Client，未指定 access 時為唯讀。ExpiresAt 只適用 Bearer，未提供時沒有期限。</summary>
public sealed record CreateClient(
    string? RequestId, string? Name, ClientAuth? Auth, ClientAccess? Access = null, string? Audience = null, string? Email = null,
    string? ExpiresAt = null, string? Purpose = null, string? Device = null);

/// <summary>修改設定，未提供的欄位維持原值，備註可用空字串清除。驗證方式不可變更，期限只能隨重設更換，否則已外洩的 token 也能延長。</summary>
public sealed record UpdateClient(
    string? RequestId, int? ExpectedVersion, string? Name = null, ClientAccess? Access = null, string? Audience = null, string? Email = null,
    string? Purpose = null, string? Device = null);

public sealed record SetClientEnabled(string? RequestId, int? ExpectedVersion, bool? Enabled);

/// <summary>換上新 token。ExpiresAt 是新 token 的期限，未提供時沒有期限，不沿用舊值。</summary>
public sealed record ResetClientToken(string? RequestId, int? ExpectedVersion, string? ExpiresAt = null);

/// <summary>刪除，除了對象與版本不需其他內容。</summary>
public sealed record ConfirmClient(string? RequestId, int? ExpectedVersion);

/// <summary>異動結果中的 Client 內容，不含 token 或其雜湊。會寫入請求紀錄供重送，因此也不含備註。</summary>
public record ClientView(int Id, string Name, ClientAuth Auth, ClientAccess Access, bool Enabled,
    string? Audience, string? Email, int Version, DateTime CreatedAtUtc, DateTime? LastAccessAtUtc)
{
    // 由實體轉成顯示內容。
    public static ClientView From(Client client) => new(client.Id, client.Name, client.Auth, client.Access, client.Enabled,
        client.Audience, client.Email, client.Version, client.CreatedAtUtc, client.LastAccessAtUtc);
}

/// <summary>後台查詢用的完整內容。備註只在這裡提供，不可放進異動結果。</summary>
public sealed record ClientDetail : ClientView
{
    static readonly TimeSpan SoonWithin = TimeSpan.FromDays(7);
    static readonly TimeSpan IdleAfter = TimeSpan.FromDays(30);

    // 沿用異動結果的共同欄位。
    ClientDetail(ClientView view) : base(view) { }

    /// <summary>首次建立 Bearer 的時間。匯入與升級前的資料無從得知，留空代表未知。</summary>
    public DateTime? BearerCreatedAtUtc { get; private init; }

    public DateTime? RotatedAtUtc { get; private init; }
    public DateTime? ExpiresAtUtc { get; private init; }
    public string? Purpose { get; private init; }
    public string? Device { get; private init; }

    /// <summary>已到期，不論是否啟用。</summary>
    public bool Expired { get; private init; }

    /// <summary>仍可使用，剩餘時間不超過 7 天。</summary>
    public bool ExpiringSoon { get; private init; }

    /// <summary>仍可使用，距最近一次成功存取滿 30 天。從未存取的不算。</summary>
    public bool Idle { get; private init; }

    // 由實體轉成查詢內容，並以同一個時刻計算提示。停用或到期的已無法存取，不再提示即將到期與閒置。
    public static ClientDetail From(Client client, DateTime nowUtc)
    {
        var expired = client.IsExpired(nowUtc);
        var usable = client.Enabled && !expired && client.Auth == ClientAuth.Bearer;
        return new(ClientView.From(client))
        {
            BearerCreatedAtUtc = client.BearerCreatedAtUtc, RotatedAtUtc = client.RotatedAtUtc, ExpiresAtUtc = client.ExpiresAtUtc,
            Purpose = client.Purpose, Device = client.Device,
            Expired = expired,
            ExpiringSoon = usable && client.ExpiresAtUtc - nowUtc <= SoonWithin,
            Idle = usable && nowUtc - client.LastAccessAtUtc >= IdleAfter,
        };
    }
}

/// <summary>全部 Client 與統計。Writable 只計啟用中的，代表目前實際能修改待辦的數量。</summary>
public sealed record ClientList(IReadOnlyList<ClientDetail> Items, int Total, int Enabled, int Disabled, int Writable);

/// <summary>異動結果。Token 只在產生的當次有值，重送時為 null。</summary>
public sealed record ClientResult(ClientView Client, string? Token = null);
