namespace NextCueX.Core;

public interface IClientStore
{
    /// <summary>列出全部 Client，包含停用的，依建立順序排列。每次都讀取資料庫，撤權才會在下一次請求生效。</summary>
    Task<IReadOnlyList<Client>> ListAsync(CancellationToken ct);

    /// <summary>由新到舊列出管理紀錄。before 為上一頁最後一筆的編號。</summary>
    Task<IReadOnlyList<AuditEntry>> ListAuditAsync(int? before, int limit, CancellationToken ct);

    /// <summary>單獨寫入一筆紀錄，用於登入、登出與未成功的異動。不接受取消，連線中斷不可略過紀錄。</summary>
    Task RecordAsync(AuditEntry entry);

    /// <summary>補上已受理請求的最後結果，同時更新請求紀錄與管理紀錄。不接受取消，實際已執行的操作須留下結果。</summary>
    Task CompleteAsync(string requestId, string responseJson, int auditId, string result);

    /// <summary>更新最近成功存取的時間。</summary>
    Task TouchAsync(int id, DateTime nowUtc, CancellationToken ct);

    /// <summary>開始寫入並取得寫入鎖，規則與 ITaskStore 相同。</summary>
    Task<IClientSession> BeginWriteAsync(CancellationToken ct);
}

/// <summary>單一管理異動的交易。未呼叫 CommitAsync 就釋放時全部回滾。</summary>
public interface IClientSession : IAsyncDisposable
{
    /// <summary>查詢已成功的管理請求。與待辦的請求紀錄分開保存，兩邊的識別碼互不影響。</summary>
    Task<RequestRecord?> FindRequestAsync(string requestId, CancellationToken ct);

    /// <summary>取得並追蹤全部 Client，供修改與檢查重複。</summary>
    Task<IReadOnlyList<Client>> ListAsync(CancellationToken ct);

    /// <summary>加入新的 Client 並取得編號，仍在交易內。</summary>
    Task AddAsync(Client client, CancellationToken ct);

    void Remove(Client client);

    /// <summary>取得並追蹤通知設定。</summary>
    Task<NotificationChannel> GetNotificationsAsync(CancellationToken ct);

    /// <summary>取得並追蹤摘要排程，從未儲存時加入部署設定的內容，隨這次異動一起寫入。</summary>
    Task<SummarySettings> GetSummariesAsync(CancellationToken ct);

    /// <summary>取得並追蹤指定類型仍會嘗試送出的投遞，包含正在送出的。</summary>
    Task<IReadOnlyList<Delivery>> ListOpenDeliveriesAsync(IReadOnlyList<DeliveryKind> kinds, CancellationToken ct);

    /// <summary>將異動、紀錄與請求結果一起提交。</summary>
    Task CommitAsync(AuditEntry entry, RequestRecord request, CancellationToken ct);
}
