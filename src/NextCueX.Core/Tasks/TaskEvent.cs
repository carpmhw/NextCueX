namespace NextCueX.Core;

/// <summary>一次成功異動的歷程。Client 為造成異動的客戶端名稱，不含任何 token 資訊。</summary>
public sealed class TaskEvent
{
    /// <summary>保留給匯入等非 token 操作的名稱，客戶端不可冒用。</summary>
    public const string SystemClient = "system";

    /// <summary>由 TODO.md 匯入的類型。時間為匯入當下，不代表事項真正進入該狀態的時間。</summary>
    public const string Imported = "Imported";

    public int Id { get; init; }
    public required int TaskId { get; init; }
    public required string Type { get; init; }
    public required string Client { get; init; }
    public required int Version { get; init; }
    public required DateTime OccurredAtUtc { get; init; }
    public required string ChangesJson { get; init; }
}
