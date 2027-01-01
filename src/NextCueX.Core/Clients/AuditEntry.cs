namespace NextCueX.Core;

public enum AuditAction
{
    Initialize, ImportClients, ResetPassword,
    Login, Logout, ChangePassword,
    CreateClient, UpdateClient, EnableClient, DisableClient, ResetToken, DeleteClient,
    ImportNotifications, UpdateNotifications, TestNotificationConnection, SendTestNotification, ResetNotifications,
    UpdateSummaries, SendTestSummary,
}

/// <summary>一次管理操作的紀錄。Target 為當時的名稱副本，Client 刪除後仍可查閱。不含密碼、token、Cookie 或待辦內容。</summary>
public sealed class AuditEntry
{
    public const string Admin = "admin";
    public const string Succeeded = "OK";

    public int Id { get; init; }
    public required DateTime OccurredAtUtc { get; init; }
    public required AuditAction Action { get; init; }

    /// <summary>操作對象。新增失敗時沒有對象，也不記錄填寫的名稱，因為可能誤貼了憑證。</summary>
    public string? Target { get; init; }

    /// <summary>變更摘要，例如名稱與權限的前後值。</summary>
    public string? Detail { get; init; }

    /// <summary>成功為 OK，失敗為錯誤代碼。</summary>
    public string Result { get; init; } = Succeeded;
}
