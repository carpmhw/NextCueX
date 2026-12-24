using System.Security.Cryptography;
using System.Text.Json;

namespace NextCueX.Core;

public static class WriteOnce
{
    // 所有寫入的共同流程：先處理重送，再執行異動，最後將資料、事件與請求結果一起提交。
    // 重送必須早於版本檢查，否則成功後的重試會變成版本衝突。
    public static async Task<T> WriteOnceAsync<T>(this ITaskStore store, TimeProvider clock, string? requestId, string operation, int? targetId,
        object content, Func<IWriteSession, DateTime, DateOnly, Task<(T Result, TaskEvent? Event)>> apply, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 200)
            throw TodoException.Invalid("requestId 為必填，最多 200 字元。");
        var hash = Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { operation, targetId, content }, TodoJson.Options)));

        await using var session = await store.BeginWriteAsync(ct);
        if (await session.FindRequestAsync(requestId, ct) is { } previous)
        {
            return previous.ContentHash == hash
                ? JsonSerializer.Deserialize<T>(previous.ResponseJson, TodoJson.Options)!
                : throw new TodoException(TodoErrorKind.Conflict, "REQUEST_ID_REUSED", "此 requestId 已用於不同內容的請求。");
        }

        var (now, today) = LocalTime.Now(clock);
        var (result, taskEvent) = await apply(session, now, today);
        await session.CommitAsync(taskEvent, new RequestRecord
        {
            RequestId = requestId,
            ContentHash = hash,
            ResponseJson = JsonSerializer.Serialize(result, TodoJson.Options),
            CreatedAtUtc = now,
        }, ct);
        return result;
    }
}
