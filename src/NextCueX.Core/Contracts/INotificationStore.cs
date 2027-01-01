namespace NextCueX.Core;

public interface INotificationStore
{
    /// <summary>取得最新提交的設定，從未設定時為空白內容。每次都讀取資料庫，變更才會在下一次請求或投遞生效。</summary>
    Task<NotificationChannel> GetAsync(CancellationToken ct);
}

public interface ISummaryStore
{
    /// <summary>取得最新提交的摘要排程，從未儲存時為部署設定的內容。與通知設定相同，每次都讀取資料庫。</summary>
    Task<SummarySettings> GetAsync(CancellationToken ct);

    /// <summary>找出已建立過投遞的鍵，不論結果。</summary>
    Task<IReadOnlySet<string>> FindKeysAsync(IReadOnlyList<string> keys, CancellationToken ct);
}

/// <summary>憑證的加解密。field 與 destination 綁入密文，換成其他欄位或主機時無法解開。</summary>
public interface ICredentialProtector
{
    /// <summary>加密並確認金鑰已寫入磁碟，否則重建容器後就無法解密。</summary>
    string Protect(string field, string destination, string value);

    /// <summary>解密。金鑰不符或密文損毀時拋出錯誤，不建立新金鑰。</summary>
    string Unprotect(string field, string destination, string value);
}

/// <summary>由管理員執行的單次測試。不建立提醒或投遞紀錄，也不重試。</summary>
public interface INotificationTester
{
    /// <summary>核對憑證是否對應到 ntfy 的帳號，不發布訊息，也無法得知主題的寫入權。</summary>
    Task<NotificationTestOutcome> CheckAccountAsync(NotificationTarget target);

    /// <summary>發布一則固定內容的通知。</summary>
    Task<NotificationTestOutcome> PublishTestAsync(NotificationTarget target);

    /// <summary>發布一則摘要範例，序號與正式投遞分開。</summary>
    Task<NotificationTestOutcome> PublishSampleAsync(NotificationTarget target, string title, string message);
}
