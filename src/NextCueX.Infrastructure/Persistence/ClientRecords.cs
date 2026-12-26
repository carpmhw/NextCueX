namespace NextCueX.Infrastructure;

/// <summary>Client 已完成初始化的標記，只有一筆。有標記就不再讀取部署設定，即使名單為空，已撤銷的 Client 才不會被舊設定帶回。</summary>
public sealed class ClientSetup
{
    public int Id { get; init; } = 1;
    public required DateTime CompletedAtUtc { get; init; }
}

/// <summary>已成功的管理請求，內容不含 token。與待辦的 RequestRecord 分表，兩邊的識別碼互不影響。</summary>
public sealed class AdminRequest
{
    public required string RequestId { get; init; }
    public required string ContentHash { get; init; }
    public required string ResponseJson { get; init; }
    public required DateTime CreatedAtUtc { get; init; }
}
