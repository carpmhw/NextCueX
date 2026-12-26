using System.Security.Cryptography;
using System.Text.Json;

namespace NextCueX.Core;

public static class WriteOnce
{
    // 待辦與提醒的寫入。
    public static Task<T> WriteOnceAsync<T>(this ITaskStore store, TimeProvider clock, string? requestId, string operation, int? targetId,
        object content, Func<IWriteSession, DateTime, DateOnly, Task<(T Result, TaskEvent? Event)>> apply, CancellationToken ct) =>
        RunAsync(store.BeginWriteAsync, (s, id) => s.FindRequestAsync(id, ct), (s, entry, request) => s.CommitAsync(entry, request, ct),
            clock, requestId, operation, targetId, content, apply, ct);

    // Client 的管理異動。結果會寫入請求紀錄，因此不可包含 token。
    public static Task<T> WriteOnceAsync<T>(this IClientStore store, TimeProvider clock, string? requestId, string operation, int? targetId,
        object content, Func<IClientSession, DateTime, Task<(T Result, AuditEntry Entry)>> apply, CancellationToken ct) =>
        RunAsync(store.BeginWriteAsync, (s, id) => s.FindRequestAsync(id, ct), (s, entry, request) => s.CommitAsync(entry, request, ct),
            clock, requestId, operation, targetId, content, (session, now, _) => apply(session, now), ct);

    // 所有寫入的共同流程：先處理重送，再執行異動，最後將資料、紀錄與請求結果一起提交。
    // 重送必須早於版本檢查，否則成功後的重試會變成版本衝突。
    static async Task<T> RunAsync<T, TSession, TEntry>(Func<CancellationToken, Task<TSession>> begin,
        Func<TSession, string, Task<RequestRecord?>> find, Func<TSession, TEntry, RequestRecord, Task> commit,
        TimeProvider clock, string? requestId, string operation, int? targetId, object content,
        Func<TSession, DateTime, DateOnly, Task<(T Result, TEntry Entry)>> apply, CancellationToken ct) where TSession : IAsyncDisposable
    {
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 200)
            throw TodoException.Invalid("requestId 為必填，最多 200 字元。");
        var hash = Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { operation, targetId, content }, TodoJson.Options)));

        await using var session = await begin(ct);
        if (await find(session, requestId) is { } previous)
        {
            return previous.ContentHash == hash
                ? JsonSerializer.Deserialize<T>(previous.ResponseJson, TodoJson.Options)!
                : throw new TodoException(TodoErrorKind.Conflict, "REQUEST_ID_REUSED", "此 requestId 已用於不同內容的請求。");
        }

        var (now, today) = LocalTime.Now(clock);
        var (result, entry) = await apply(session, now, today);
        await commit(session, entry, new RequestRecord
        {
            RequestId = requestId,
            ContentHash = hash,
            ResponseJson = JsonSerializer.Serialize(result, TodoJson.Options),
            CreatedAtUtc = now,
        });
        return result;
    }
}
