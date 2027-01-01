using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NextCueX.Core;

namespace NextCueX.Infrastructure;

/// <summary>
/// 找出到期的通知並送出。所有判斷都以資料庫內容為準，因此重啟後會自動接續。
/// 同一時間只可有一個執行個體，由背景排程依序呼叫。
/// </summary>
public sealed class NotificationDispatcher(
    NextCueXDbContext db, TaskService tasks, NtfyNotifier notifier, ICredentialProtector protector, NotificationOptions options, TimeProvider clock, ILogger<NotificationDispatcher> logger)
{
    /// <summary>提醒在這段時間內補送，更早的只列入漏送通知。</summary>
    static readonly TimeSpan CatchUp = TimeSpan.FromHours(24);

    /// <summary>早報與週報錯過這段時間就略過，避免下午才收到早報。</summary>
    static readonly TimeSpan SummaryWindow = TimeSpan.FromHours(4);

    static readonly TimeOnly DailyAt = new(8, 0);
    static readonly TimeOnly WeeklyAt = new(20, 0);

    // 執行一輪：先排定，再逐一送出。停用或隔離期間完全不處理，既有的提醒與投遞原樣保留，恢復後依補送規則處理。
    public async Task RunAsync(CancellationToken ct)
    {
        if (options.Isolated || !await PlanAsync(ct))
            return;
        var (now, _) = LocalTime.Now(clock);
        var due = await db.Deliveries.Where(d => d.NextAttemptAtUtc <= now).OrderBy(d => d.Id).Select(d => d.Id).ToListAsync(ct);
        foreach (var id in due)
        {
            if (!await SendAsync(id, ct))
                return;
        }
    }

    // 是否有通知連續三次未成功且仍在重試。通知本身送不出去，只能由服務狀態告知。
    public static Task<bool> IsFailingAsync(NextCueXDbContext db, CancellationToken ct) =>
        db.Deliveries.AnyAsync(d => d.NextAttemptAtUtc != null && d.Attempts >= Delivery.FailingAttempts, ct);

    // 將到期的提醒與摘要轉成投遞紀錄。投遞鍵唯一，因此每次排程最多一筆。通知停用時回傳 false。
    async Task<bool> PlanAsync(CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!(await ReadChannelAsync(ct)).Enabled)
            return false;
        var (now, today) = LocalTime.Now(clock);
        var cutoff = now - CatchUp;

        var due = await db.Reminders.Where(r => r.Status == ReminderStatus.Pending && r.RemindAtUtc <= now
            && (r.RemindAtUtc < cutoff || !db.Deliveries.Any(d => d.ReminderId == r.Id && d.ReminderVersion == r.Version)))
            .OrderBy(r => r.RemindAtUtc).ThenBy(r => r.Id).ToListAsync(ct);
        foreach (var reminder in due.Where(r => r.RemindAtUtc >= cutoff))
        {
            db.Deliveries.Add(new()
            {
                Key = KeyOf(reminder), Kind = DeliveryKind.Reminder, ReminderId = reminder.Id, ReminderVersion = reminder.Version,
                ScheduledAtUtc = reminder.RemindAtUtc, NextAttemptAtUtc = now,
            });
        }

        // 還沒送出的漏送通知可以繼續併入，通知服務長時間中斷後才不會一次收到好幾則。
        if (due.Where(r => r.RemindAtUtc < cutoff).ToArray() is { Length: > 0 } missed)
        {
            var notice = await db.Deliveries.FirstOrDefaultAsync(d => d.Kind == DeliveryKind.Missed && d.Status == DeliveryStatus.Pending, ct);
            if (notice is null)
            {
                notice = new() { Key = $"missed-{KeyOf(missed[0])}", Kind = DeliveryKind.Missed, ScheduledAtUtc = now, NextAttemptAtUtc = now };
                db.Deliveries.Add(notice);
                await db.SaveChangesAsync(ct);
            }
            foreach (var reminder in missed)
                reminder.Miss(notice.Id);
        }

        if (options.DailySummary)
            await PlanSummaryAsync(DeliveryKind.Daily, today, DailyAt, now, ct);
        if (options.WeeklySummary && today.DayOfWeek == DayOfWeek.Sunday)
            await PlanSummaryAsync(DeliveryKind.Weekly, today, WeeklyAt, now, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    // 讀取最新提交的通知設定。須在交易內呼叫，開關、目的地與憑證才會是同一個版本。
    Task<NotificationChannel> ReadChannelAsync(CancellationToken ct) => db.NotificationSettings.AsNoTracking().SingleAsync(ct);

    // 在時段內且當天尚未排定時，新增一次摘要。
    async Task PlanSummaryAsync(DeliveryKind kind, DateOnly today, TimeOnly time, DateTime now, CancellationToken ct)
    {
        var at = TimeZoneInfo.ConvertTimeToUtc(today.ToDateTime(time), LocalTime.Default);
        var key = $"{kind.ToString().ToLowerInvariant()}-{today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        if (now >= at && now < at + SummaryWindow && !await db.Deliveries.AnyAsync(d => d.Key == key, ct))
            db.Deliveries.Add(new() { Key = key, Kind = kind, ScheduledAtUtc = at, NextAttemptAtUtc = now });
    }

    // 送出一筆。連線期間不持有資料庫交易，使用者的操作才不會被通知服務拖住。
    // 開始前重新讀取設定，已停用時不領取並回傳 false；開始後的變更不影響這一筆的結算。
    async Task<bool> SendAsync(int id, CancellationToken ct)
    {
        NotificationTarget target;
        string key, title, message;
        DeliveryStatus previous;
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            var channel = await ReadChannelAsync(ct);
            if (!channel.Enabled)
                return false;
            target = channel.Open(protector)!; // 須早於領取，無法解密時才不會消耗嘗試次數
            var (delivery, reminder) = await LoadAsync(id, ct);
            var (now, _) = LocalTime.Now(clock);
            if (await ComposeAsync(delivery, reminder, now, ct) is not { } content)
            {
                delivery.Stop();
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return true;
            }
            (key, previous, (title, message)) = (delivery.Key, delivery.Status, content);
            db.DeliveryAttempts.Add(delivery.Begin(now));
            reminder?.Settle(ReminderStatus.Unknown);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        var (outcome, failure, error) = await notifier.SendAsync(target, key, title, message, ct);
        var status = outcome switch
        {
            SendOutcome.Sent => DeliveryStatus.Sent,
            SendOutcome.NotSent => previous,
            _ => DeliveryStatus.Unknown,
        };

        // 已經送出，因此即使服務正要停止也要記下結果。
        await using (var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None))
        {
            var (delivery, reminder) = await LoadAsync(id, CancellationToken.None);
            delivery.Finish(status, error);
            (await db.DeliveryAttempts.SingleAsync(a => a.DeliveryId == id && a.Number == delivery.Attempts)).Settle(LocalTime.Now(clock).Utc, outcome, failure);
            // 送出期間使用者可能已改期或取消，此時提醒屬於新的排程，不可覆寫
            if (reminder is not null && reminder.Version == delivery.ReminderVersion)
            {
                if (delivery.Status == DeliveryStatus.Stopped)
                    reminder.Cancel(LocalTime.Now(clock).Utc); // 待辦已在途中結束，且確定沒有送出
                else
                    reminder.Settle(delivery.Status switch
                    {
                        DeliveryStatus.Sent => ReminderStatus.Sent,
                        DeliveryStatus.Pending => ReminderStatus.Pending,
                        _ => ReminderStatus.Unknown,
                    });
            }
            await db.SaveChangesAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
            if (outcome == SendOutcome.Sent)
                logger.LogInformation("通知已送出：{Key}", key);
            else
                logger.LogWarning("通知{Result}：{Key}，第 {Attempts} 次，{Error}", outcome == SendOutcome.Unknown ? "結果未知" : "未送出", key, delivery.Attempts, error);
        }
        return true;
    }

    // 在交易內重新讀取，不沿用先前追蹤的舊內容。
    async Task<(Delivery Delivery, Reminder? Reminder)> LoadAsync(int id, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var delivery = await db.Deliveries.SingleAsync(d => d.Id == id, ct);
        return (delivery, delivery.ReminderId is { } reminderId ? await db.Reminders.SingleAsync(r => r.Id == reminderId, ct) : null);
    }

    // 以目前的資料產生內容，預設只含標題。回傳 null 代表已不需要送出。
    async Task<(string Title, string Message)?> ComposeAsync(Delivery delivery, Reminder? reminder, DateTime now, CancellationToken ct)
    {
        switch (delivery.Kind)
        {
            case DeliveryKind.Reminder:
                var task = await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == reminder!.TaskId, ct);
                if (task.IsClosed || reminder!.Version != delivery.ReminderVersion || reminder.RemindAtUtc < now - CatchUp)
                    return null;
                var late = now - reminder.RemindAtUtc > TimeSpan.FromMinutes(5);
                return (late ? $"待辦提醒（原定 {Local(reminder.RemindAtUtc)}）" : "待辦提醒", task.Title);

            case DeliveryKind.Missed:
                if (delivery.Status == DeliveryStatus.Unknown && delivery.ScheduledAtUtc < now - CatchUp)
                    return null;
                var missed = await db.Reminders.Where(r => r.NoticeId == delivery.Id)
                    .Join(db.Tasks.Where(t => t.Status != TodoStatus.Done && t.Status != TodoStatus.Cancelled), r => r.TaskId, t => t.Id,
                        (r, t) => new { r.RemindAtUtc, r.Id, t.Title })
                    .OrderBy(r => r.RemindAtUtc).ThenBy(r => r.Id).ToListAsync(ct);
                return missed.Count == 0 ? null
                    : ($"漏送的提醒 {missed.Count} 筆", Lines(missed.Select(r => $"{Local(r.RemindAtUtc)} {r.Title}"), 20));

            default:
                if (now >= delivery.ScheduledAtUtc + SummaryWindow)
                    return null;
                var day = LocalTime.DateIn(delivery.ScheduledAtUtc, LocalTime.Default);
                var weekly = delivery.Kind == DeliveryKind.Weekly;
                // 週報在週日晚上送出，內容為接下來的週一至週日
                var summary = await tasks.SummarizeAsync(weekly ? day.AddDays(1) : day, weekly ? SummaryRange.Week : SummaryRange.Day, ct);
                var groups = summary.Groups.Where(g => g.Count > 0)
                    .Select(g => $"【{g.Label}】{g.Count} 筆\n{Lines(g.Items.Select(t => t.Title), 5)}").ToArray();
                return (weekly ? $"週報 {Day(summary.From)}–{Day(summary.To)}" : $"早報 {Day(day)} {LocalTime.Weekday(day)}",
                    groups.Length == 0 ? "目前沒有待處理的事項" : string.Join('\n', groups));
        }
    }

    // 逐行列出，超過上限時只說明剩餘筆數。
    static string Lines(IEnumerable<string> items, int limit)
    {
        var all = items.ToArray();
        return string.Join('\n', all.Take(limit).Select(item => $"・{item}")) + (all.Length > limit ? $"\n…另有 {all.Length - limit} 筆" : "");
    }

    // 同一提醒改期後版本不同，因此會得到新的投遞鍵。
    static string KeyOf(Reminder reminder) => $"reminder-{reminder.Id}-v{reminder.Version}";

    // 通知中的日期不含年份，方便在手機上閱讀。
    static string Day(DateOnly date) => date.ToString("M/d", CultureInfo.InvariantCulture);

    // 通知中的時間一律為服務時區。
    static string Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, LocalTime.Default).ToString("M/d HH:mm", CultureInfo.InvariantCulture);
}
