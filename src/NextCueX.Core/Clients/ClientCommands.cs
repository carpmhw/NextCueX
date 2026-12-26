namespace NextCueX.Core;

// 與待辦相同，必填欄位也宣告為可空，由 ClientService 回報缺少的欄位。

/// <summary>建立 Client，未指定 access 時為唯讀。</summary>
public sealed record CreateClient(
    string? RequestId, string? Name, ClientAuth? Auth, ClientAccess? Access = null, string? Audience = null, string? Email = null);

/// <summary>修改設定，未提供的欄位維持原值。驗證方式不可變更。</summary>
public sealed record UpdateClient(
    string? RequestId, int? ExpectedVersion, string? Name = null, ClientAccess? Access = null, string? Audience = null, string? Email = null);

public sealed record SetClientEnabled(string? RequestId, int? ExpectedVersion, bool? Enabled);

/// <summary>重設 token 或刪除，除了對象與版本不需其他內容。</summary>
public sealed record ConfirmClient(string? RequestId, int? ExpectedVersion);

/// <summary>可顯示的 Client 內容，不含 token 或其雜湊。</summary>
public sealed record ClientView(int Id, string Name, ClientAuth Auth, ClientAccess Access, bool Enabled,
    string? Audience, string? Email, int Version, DateTime CreatedAtUtc, DateTime? LastAccessAtUtc)
{
    // 由實體轉成顯示內容。
    public static ClientView From(Client client) => new(client.Id, client.Name, client.Auth, client.Access, client.Enabled,
        client.Audience, client.Email, client.Version, client.CreatedAtUtc, client.LastAccessAtUtc);
}

/// <summary>全部 Client 與統計。Writable 只計啟用中的，代表目前實際能修改待辦的數量。</summary>
public sealed record ClientList(IReadOnlyList<ClientView> Items, int Total, int Enabled, int Disabled, int Writable);

/// <summary>異動結果。Token 只在產生的當次有值，重送時為 null。</summary>
public sealed record ClientResult(ClientView Client, string? Token = null);
