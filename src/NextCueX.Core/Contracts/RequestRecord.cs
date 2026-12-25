namespace NextCueX.Core;

/// <summary>已成功的寫入請求。目前不清理，因此符合至少保留 30 天；未成功的請求不記錄，可用原識別碼重試。</summary>
public sealed class RequestRecord
{
    public required string RequestId { get; init; }
    public required string ContentHash { get; init; }
    public required string ResponseJson { get; init; }
    public required DateTime CreatedAtUtc { get; init; }
}
