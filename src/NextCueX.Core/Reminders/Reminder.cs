namespace NextCueX.Core;

/// <summary>
/// Sent 代表通知服務已接受，不代表手機已顯示。
/// Unknown 代表送出後沒有收到結果，可能已送達，也可能沒有。
/// </summary>
public enum ReminderStatus { Pending, Sent, Unknown, Missed, Cancelled }

public enum DeliveryKind { Reminder, Missed, Daily, Weekly, Evening }

/// <summary>Stopped 代表確定沒有送出，且不再嘗試。</summary>
public enum DeliveryStatus { Pending, Sent, Unknown, Stopped }

/// <summary>主動不送出的原因。Empty 為沒有任何事項，且使用者選擇略過空報。</summary>
public enum SkipReason { Empty }

/// <summary>單次提醒。時間與待辦期限各自獨立，修改其中一個不影響另一個。</summary>
public sealed class Reminder
{
    public int Id { get; private set; }
    public required int TaskId { get; init; }
    public DateTime RemindAtUtc { get; private set; }
    public ReminderStatus Status { get; private set; }

    /// <summary>告知此提醒漏送的那一則合併通知。</summary>
    public int? NoticeId { get; private set; }

    public DateTime CreatedAtUtc { get; init; }
    public DateTime UpdatedAtUtc { get; private set; }

    /// <summary>只在時間改變或取消時增加，投遞結果不影響。排程以此分辨自己是否已過時。</summary>
    public int Version { get; private set; }

    // 設定時間並重新等待送出。已送出或漏送的提醒也可再次使用，例如「延後一小時」。
    public void Schedule(DateTime atUtc, DateTime nowUtc)
    {
        (RemindAtUtc, Status, NoticeId, UpdatedAtUtc) = (atUtc, ReminderStatus.Pending, null, nowUtc);
        Version++;
    }

    // 停用提醒。已有結果的提醒沒有東西可取消，須明確告知，而不是假裝收回。
    public void Cancel(DateTime nowUtc)
    {
        if (Status is not (ReminderStatus.Pending or ReminderStatus.Unknown))
            throw new TodoException(TodoErrorKind.Conflict, "REMINDER_NOT_PENDING", $"提醒目前為 {Status}，沒有可取消的通知。");
        (Status, UpdatedAtUtc) = (ReminderStatus.Cancelled, nowUtc);
        Version++;
    }

    // 記錄投遞結果。不改版本，使用者手上的版本才不會因通知送出而失效。
    public void Settle(ReminderStatus status) => Status = status;

    // 標示為漏送，並歸入一則合併通知。
    public void Miss(int noticeId) => (Status, NoticeId) = (ReminderStatus.Missed, noticeId);
}

/// <summary>一次排程的投遞紀錄。重試沿用同一筆與同一個 Key，不保存通知內容。</summary>
public sealed class Delivery
{
    const int MaxBackoffMinutes = 15;

    /// <summary>已有結果但未確認成功的嘗試達到這個次數，且仍可重試時，視為連續失敗。</summary>
    public const int FailingAttempts = 3;

    public int Id { get; private set; }

    /// <summary>唯一投遞鍵，同時作為 ntfy 的序號，重送時手機會更新原通知而不是再跳一則。只可含英數字、- 與 _。</summary>
    public required string Key { get; init; }

    public required DeliveryKind Kind { get; init; }
    public int? ReminderId { get; init; }
    public int? ReminderVersion { get; init; }
    public required DateTime ScheduledAtUtc { get; init; }
    public DeliveryStatus Status { get; private set; }
    public int Attempts { get; private set; }
    public DateTime? LastAttemptAtUtc { get; private set; }

    /// <summary>下次嘗試的時間，null 代表已結束。</summary>
    public DateTime? NextAttemptAtUtc { get; set; }

    public string? LastError { get; private set; }

    /// <summary>因使用者的偏好而停止。狀態仍依實際嘗試判斷，曾經結果未知時不會改稱沒有送出。</summary>
    public SkipReason? SkipReason { get; private set; }

    // 指定時刻仍有效的下次嘗試，null 代表不會再試。摘要到達補送期限就略過，下次時間不在期限之前的也不算數。
    // 提醒與漏送通知沒有這個期限，由排程依各自的補送規則決定。讀取時一律經由這裡，才不會把無效的時間當成會重試。
    public DateTime? RetryAt(DateTime nowUtc)
    {
        if (!SummarySettings.Kinds.Contains(Kind))
            return NextAttemptAtUtc;
        var end = ScheduledAtUtc + SummarySchedule.Window;
        return nowUtc < end && NextAttemptAtUtc < end ? NextAttemptAtUtc : null;
    }

    // 送出前先標示為結果未知並排好重試，並回傳這次嘗試的紀錄。送出途中程式中斷時，留下的紀錄才會如實，且重啟後會再試。
    public DeliveryAttempt Begin(DateTime nowUtc)
    {
        Status = DeliveryStatus.Unknown;
        Attempts++;
        LastAttemptAtUtc = nowUtc;
        NextAttemptAtUtc = nowUtc.AddMinutes(Math.Min(Math.Pow(2, Attempts - 1), MaxBackoffMinutes));
        NextAttemptAtUtc = RetryAt(nowUtc);
        return new() { DeliveryId = Id, Number = Attempts, StartedAtUtc = nowUtc };
    }

    // 記錄結果。確定沒送出時回到嘗試前的狀態：先前若曾結果未知，這次失敗並不能證明前一次沒送達。
    // 送出途中待辦可能已結束而停用此筆，也可能已過補送期限，此時只記錄結果，不可重新排入重試。
    public void Finish(DeliveryStatus status, string? error, DateTime nowUtc)
    {
        NextAttemptAtUtc = RetryAt(nowUtc);
        (Status, LastError) = (status == DeliveryStatus.Pending && NextAttemptAtUtc is null ? DeliveryStatus.Stopped : status, error);
        if (status == DeliveryStatus.Sent)
            NextAttemptAtUtc = null;
    }

    // 不再嘗試。結果未知者維持原狀，不可改稱沒有送出。
    public void Stop()
    {
        NextAttemptAtUtc = null;
        if (Status == DeliveryStatus.Pending)
            Status = DeliveryStatus.Stopped;
    }

    // 依偏好不送出，並記下原因。紀錄保留，同一期別才不會再建立。
    public void Skip(SkipReason reason)
    {
        SkipReason = reason;
        Stop();
    }
}
