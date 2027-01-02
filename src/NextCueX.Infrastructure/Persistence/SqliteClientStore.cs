using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using NextCueX.Core;

namespace NextCueX.Infrastructure;

public sealed class SqliteClientStore(NextCueXDbContext db, Lazy<SummaryDefaults> defaults) : IClientStore
{
    // 不追蹤也不快取，單人規模下每次讀取的成本可以忽略。
    public async Task<IReadOnlyList<Client>> ListAsync(CancellationToken ct) =>
        await db.Clients.AsNoTracking().OrderBy(c => c.Id).ToListAsync(ct);

    // 時間只到秒，因此以編號作為先後順序。
    public async Task<IReadOnlyList<AuditEntry>> ListAuditAsync(int? before, int limit, CancellationToken ct) =>
        await db.AuditEntries.AsNoTracking().Where(e => before == null || e.Id < before)
            .OrderByDescending(e => e.Id).Take(limit).ToListAsync(ct);

    // 先前的異動可能因失敗而仍被追蹤，須清除才不會隨這筆紀錄一起寫入。
    public async Task RecordAsync(AuditEntry entry)
    {
        db.ChangeTracker.Clear();
        db.AuditEntries.Add(entry);
        await db.SaveChangesAsync();
    }

    // 受理時已提交，因此只更新結果欄位。兩者同成同敗，重送讀到的結果才會與紀錄一致。
    public async Task CompleteAsync(string requestId, string responseJson, int auditId, string result)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.AdminRequests.Where(r => r.RequestId == requestId).ExecuteUpdateAsync(set => set.SetProperty(r => r.ResponseJson, responseJson));
        await db.AuditEntries.Where(e => e.Id == auditId).ExecuteUpdateAsync(set => set.SetProperty(e => e.Result, result));
        await transaction.CommitAsync();
    }

    // 直接更新單一欄位，不讀取也不影響版本。同一秒內的重複請求不必再寫。
    public Task TouchAsync(int id, DateTime nowUtc, CancellationToken ct) =>
        db.Clients.Where(c => c.Id == id && (c.LastAccessAtUtc == null || c.LastAccessAtUtc < nowUtc))
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.LastAccessAtUtc, nowUtc), ct);

    // 與待辦相同，以 BEGIN IMMEDIATE 先取得寫入鎖。
    public async Task<IClientSession> BeginWriteAsync(CancellationToken ct) =>
        new ClientSession(db, defaults, await db.Database.BeginTransactionAsync(ct));

    sealed class ClientSession(NextCueXDbContext db, Lazy<SummaryDefaults> defaults, IDbContextTransaction transaction) : IClientSession
    {
        // 查詢已成功的管理請求，供重送判斷。
        public Task<RequestRecord?> FindRequestAsync(string requestId, CancellationToken ct) =>
            db.AdminRequests.Where(r => r.RequestId == requestId).Select(r => new RequestRecord
            {
                RequestId = r.RequestId, ContentHash = r.ContentHash, ResponseJson = r.ResponseJson, CreatedAtUtc = r.CreatedAtUtc,
            }).SingleOrDefaultAsync(ct);

        // 取得並追蹤全部 Client。
        public async Task<IReadOnlyList<Client>> ListAsync(CancellationToken ct) => await db.Clients.OrderBy(c => c.Id).ToListAsync(ct);

        // 先寫入以取得編號，回應內容才完整。
        public async Task AddAsync(Client client, CancellationToken ct)
        {
            db.Clients.Add(client);
            await db.SaveChangesAsync(ct);
        }

        // 待辦歷程只保存名稱，沒有外部鍵，因此刪除不影響舊紀錄。
        public void Remove(Client client) => db.Clients.Remove(client);

        // 服務啟動時已建立這一筆，因此必定存在。
        public Task<NotificationChannel> GetNotificationsAsync(CancellationToken ct) => db.NotificationSettings.SingleAsync(ct);

        // 已持有寫入鎖，因此兩個首次儲存不會同時建立。
        public async Task<SummarySettings> GetSummariesAsync(CancellationToken ct)
        {
            if (await db.SummarySettings.SingleOrDefaultAsync(ct) is { } settings)
                return settings;
            return db.SummarySettings.Add(SummarySettings.From(defaults.Value)).Entity;
        }

        // 取得並追蹤未結束的投遞。
        public async Task<IReadOnlyList<Delivery>> ListOpenDeliveriesAsync(IReadOnlyList<DeliveryKind> kinds, CancellationToken ct) =>
            await db.Deliveries.Where(d => d.NextAttemptAtUtc != null && kinds.Contains(d.Kind)).ToListAsync(ct);

        // 寫入紀錄與請求結果後提交，與先前的異動同成同敗。
        public async Task CommitAsync(AuditEntry entry, RequestRecord request, CancellationToken ct)
        {
            db.AuditEntries.Add(entry);
            db.AdminRequests.Add(new()
            {
                RequestId = request.RequestId, ContentHash = request.ContentHash, ResponseJson = request.ResponseJson, CreatedAtUtc = request.CreatedAtUtc,
            });
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        // 未提交時由交易的釋放動作回滾。
        public ValueTask DisposeAsync() => transaction.DisposeAsync();
    }
}
