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
    NextCueXDbContext db, TaskService tasks, NtfyNotifier notifier, ICredentialProtector protector, ISummaryStore summaries, SummarySchedule schedule,
    NotificationOptions options, TimeProvider clock, ILogger<NotificationDispatcher> logger)
{
    /// <summary>提醒在這段時間內補送，更早的只列入漏送通知。</summary>
    static readonly TimeSpan CatchUp = TimeSpan.FromHours(24);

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

    // 將到期的提醒與摘要轉成投遞紀錄。投遞鍵唯一，因此每次排程最多一筆。通知停用時回傳 false。
    async Task<bool> PlanAsync(CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!(await ReadChannelAsync(ct)).Enabled)
            return false;
        var (now, _) = LocalTime.Now(clock);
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

        // 過了補送期限，或下次時間落在期限之外的摘要不會再送，包含舊版留下的。不等到重試時間才處理，紀錄才不會一直停在等待重試
        var retrying = await db.Deliveries.Where(d => d.NextAttemptAtUtc != null && SummarySettings.Kinds.Contains(d.Kind)).ToListAsync(ct);
        foreach (var delivery in retrying.Where(d => d.RetryAt(now) is null))
            delivery.Stop();

        var settings = await summaries.GetAsync(ct);
        foreach (var kind in SummarySettings.Kinds)
        {
            var (open, _) = await schedule.ListAsync(kind, settings.PlanOf(kind), now, until: now, ct);
            db.Deliveries.AddRange(open.Select(slot => new Delivery
            {
                Key = SummarySchedule.KeyOf(kind, slot.Day), Kind = kind, ScheduledAtUtc = slot.AtUtc, NextAttemptAtUtc = now,
            }));
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    // 讀取最新提交的通知設定。須在交易內呼叫，開關、目的地與憑證才會是同一個版本。
    Task<NotificationChannel> ReadChannelAsync(CancellationToken ct) => db.NotificationSettings.AsNoTracking().SingleAsync(ct);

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
            var (now, _) = LocalTime.Now(clock);
            delivery.Finish(status, error, now);
            (await db.DeliveryAttempts.SingleAsync(a => a.DeliveryId == id && a.Number == delivery.Attempts)).Settle(now, outcome, failure);
            // 送出期間使用者可能已改期或取消，此時提醒屬於新的排程，不可覆寫
            if (reminder is not null && reminder.Version == delivery.ReminderVersion)
            {
                if (delivery.Status == DeliveryStatus.Stopped)
                    reminder.Cancel(now); // 待辦已在途中結束，且確定沒有送出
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

    // 以目前的資料產生內容，預設只含標題。回傳 null 代表已不需要送出，依偏好略過時另外標明原因。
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
                    : ($"漏送的提醒 {missed.Count} 筆", SummaryMessage.Lines([.. missed.Select(r => $"{Local(r.RemindAtUtc)} {r.Title}")], 20));

            default:
                // 後台關閉時已停止待重試的投遞，這裡另外處理送出前才關閉，以及部署設定的舊開關
                var plan = (await summaries.GetAsync(ct)).PlanOf(delivery.Kind);
                if (!plan.Enabled || now >= delivery.ScheduledAtUtc + SummarySchedule.Window)
                    return null;
                var summary = await tasks.SummarizeForAsync(delivery.Kind, LocalTime.DateIn(delivery.ScheduledAtUtc, LocalTime.Default), ct);
                var groups = summary.Groups.Where(g => g.Count > 0).Select(g => (g.Label, (IReadOnlyList<string>)[.. g.Items.Select(t => t.Title)])).ToArray();
                if (groups.Length == 0 && plan.SkipEmpty)
                {
                    delivery.Skip(SkipReason.Empty);
                    return null;
                }
                return SummaryMessage.Compose(delivery.Kind, summary.From, summary.To, groups);
        }
    }

    // 同一提醒改期後版本不同，因此會得到新的投遞鍵。
    static string KeyOf(Reminder reminder) => $"reminder-{reminder.Id}-v{reminder.Version}";

    // 通知中的時間一律為服務時區，日期不含年份，方便在手機上閱讀。
    static string Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, LocalTime.Default).ToString("M/d HH:mm", CultureInfo.InvariantCulture);
}
