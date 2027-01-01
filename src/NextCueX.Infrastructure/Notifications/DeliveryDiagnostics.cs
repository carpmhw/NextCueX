using Microsoft.EntityFrameworkCore;
using NextCueX.Core;

namespace NextCueX.Infrastructure;

/// <summary>查詢範圍。From 與 To 為服務當地的排定日期，包含當天，兩者皆空代表全部期間。Failure 比對各筆最近一次失敗的分類。</summary>
public sealed record DeliveryFilter(
    DateOnly? From = null, DateOnly? To = null, DeliveryKind? Kind = null, DeliveryStatus? Status = null, SendFailure? Failure = null);

public sealed record DeliveryCount(DeliveryKind Kind, DeliveryStatus Status, int Count);

/// <summary>
/// 觀測到的中斷：連續沒有確認成功的嘗試，直到下一次被接受。沒有通知要送時無從得知，因此不代表整段期間都停機。
/// RecoveredAtUtc 為 null 代表尚未觀測到恢復。StartKnown 為 false 代表更早的嘗試沒有紀錄，實際起點可能更早。
/// </summary>
public sealed record DeliveryOutage(DateTime FirstAtUtc, DateTime LastAtUtc, int NotSent, int Unknown, DateTime? RecoveredAtUtc, bool StartKnown);

/// <summary>
/// 投遞概況。Total 與 Counts 依查詢範圍以投遞計算，重試不重複計入；其餘為全部紀錄的現況，不受範圍影響。
/// Enabled 為後台的開關，Isolated 優先於它，兩者都會使排定的重試暫停。時間為 null 代表沒有紀錄。
/// </summary>
public sealed record DeliveryStats(
    DateTime AsOfUtc, bool Enabled, bool Isolated, DateOnly? From, DateOnly? To, int Total, IReadOnlyList<DeliveryCount> Counts,
    int PendingReminders, int Failing, DateTime? LastAcceptedAtUtc, DateTime? LastFailedAtUtc, DateTime? LastUnknownAtUtc,
    DateTime? TrackedSinceUtc, IReadOnlyList<DeliveryOutage> Outages);

/// <summary>
/// 一筆投遞，只含可供管理員查看的欄位，不含提醒內容與原始錯誤。Attempts 為已開始的次數，Unsettled 為其中還沒有結果的次數。
/// NextAttemptAtUtc 只在仍會重試時提供。HistoryComplete 為 false 代表部分嘗試早於開始記錄歷程的時間。
/// </summary>
public sealed record DeliveryItem(
    int Id, DeliveryKind Kind, DateTime ScheduledAtUtc, DeliveryStatus Status, int Attempts, int Retries, int Unsettled,
    DateTime? LastAttemptAtUtc, DateTime? NextAttemptAtUtc, SendFailure? LastFailure, bool Failing, bool HistoryComplete, SkipReason? SkipReason);

public sealed record DeliveryPage(IReadOnlyList<DeliveryItem> Items, int Total, int Page, int PageSize);

public sealed record DeliveryAttemptView(int Number, DateTime StartedAtUtc, DateTime? SettledAtUtc, SendOutcome Outcome, SendFailure? Failure);

/// <summary>供管理員追查投遞的唯讀查詢，不領取、不修改投遞，也不連線。</summary>
public sealed class DeliveryDiagnostics(NextCueXDbContext db, NotificationOptions options)
{
    const int PageSize = 50;
    const int MaxOutages = 10;

    // 列出連續失敗的投遞編號：至少三次已有結果而未確認成功，且仍可重試。統計、明細與服務狀態共用，三者才會一致。
    // 進行中或途中中斷的嘗試還沒有結果，不算未成功；升級前沒有歷程的也無法證明，因此不計入。
    public static async Task<IReadOnlyList<int>> ListFailingAsync(NextCueXDbContext db, DateTime asOfUtc, CancellationToken ct) =>
        [.. (await db.Deliveries.AsNoTracking().Where(d => d.NextAttemptAtUtc != null && d.Attempts >= Delivery.FailingAttempts
            && db.DeliveryAttempts.Count(a => a.DeliveryId == d.Id && a.SettledAtUtc != null && a.Outcome != SendOutcome.Sent) >= Delivery.FailingAttempts)
            .ToListAsync(ct)).Where(d => d.RetryAt(asOfUtc) is not null).Select(d => d.Id)];

    // 取得觀測當下的概況。
    public async Task<DeliveryStats> GetDeliveryStatsAsync(DateTime asOfUtc, DeliveryFilter filter, CancellationToken ct)
    {
        var counts = await Filter(filter).GroupBy(d => new { d.Kind, d.Status }).OrderBy(g => g.Key.Kind).ThenBy(g => g.Key.Status)
            .Select(g => new DeliveryCount(g.Key.Kind, g.Key.Status, g.Count())).ToListAsync(ct);
        // 提醒改期後舊的投遞不再有效，因此須核對版本
        var pending = await db.Reminders.CountAsync(r => r.Status == ReminderStatus.Pending || (r.Status == ReminderStatus.Unknown
            && db.Deliveries.Any(d => d.ReminderId == r.Id && d.ReminderVersion == r.Version && d.NextAttemptAtUtc != null)), ct);
        var failing = (await ListFailingAsync(db, asOfUtc, ct)).Count;
        return new(asOfUtc, await db.NotificationSettings.AnyAsync(c => c.Enabled, ct), options.Isolated, filter.From, filter.To,
            counts.Sum(c => c.Count), counts, pending, failing,
            await LastAsync(SendOutcome.Sent, ct), await LastAsync(SendOutcome.NotSent, ct), await LastAsync(SendOutcome.Unknown, ct),
            await db.DeliveryAttempts.OrderBy(a => a.Id).Select(a => (DateTime?)a.StartedAtUtc).FirstOrDefaultAsync(ct), await ListOutagesAsync(ct));
    }

    // 依排定時間由新到舊列出一頁，是否仍會重試以觀測時刻判斷。
    public async Task<DeliveryPage> ListAsync(DateTime asOfUtc, DeliveryFilter filter, int page, CancellationToken ct)
    {
        if (page is < 1 or > 1_000_000)
            throw TodoException.Invalid("page 須為 1 至 1000000。");
        var deliveries = Filter(filter);
        var total = await deliveries.CountAsync(ct);
        var rows = await deliveries.OrderByDescending(d => d.ScheduledAtUtc).ThenByDescending(d => d.Id).Skip((page - 1) * PageSize).Take(PageSize)
            .Select(d => new
            {
                Delivery = d, Tracked = db.DeliveryAttempts.Count(a => a.DeliveryId == d.Id),
                Unsettled = db.DeliveryAttempts.Count(a => a.DeliveryId == d.Id && a.SettledAtUtc == null),
                LastFailure = db.DeliveryAttempts.Where(a => a.DeliveryId == d.Id && a.Failure != null).OrderByDescending(a => a.Number).Select(a => a.Failure).FirstOrDefault(),
            }).ToListAsync(ct);
        var failing = await ListFailingAsync(db, asOfUtc, ct);
        return new([.. rows.Select(r => new DeliveryItem(r.Delivery.Id, r.Delivery.Kind, r.Delivery.ScheduledAtUtc, r.Delivery.Status, r.Delivery.Attempts,
            Math.Max(r.Delivery.Attempts - 1, 0), r.Unsettled, r.Delivery.LastAttemptAtUtc, r.Delivery.RetryAt(asOfUtc), r.LastFailure,
            failing.Contains(r.Delivery.Id), r.Tracked == r.Delivery.Attempts, r.Delivery.SkipReason))], total, page, PageSize);
    }

    // 列出一筆投遞的每次嘗試。
    public async Task<IReadOnlyList<DeliveryAttemptView>> ListAttemptsAsync(int deliveryId, CancellationToken ct) =>
        await db.DeliveryAttempts.Where(a => a.DeliveryId == deliveryId).OrderBy(a => a.Number)
            .Select(a => new DeliveryAttemptView(a.Number, a.StartedAtUtc, a.SettledAtUtc, a.Outcome, a.Failure)).ToListAsync(ct);

    // 套用查詢範圍，統計與明細共用，兩者才會一致。
    IQueryable<Delivery> Filter(DeliveryFilter filter)
    {
        var (from, before) = LocalTime.RangeUtc(filter.From, filter.To);
        var deliveries = db.Deliveries.AsNoTracking();
        if (from is not null)
            deliveries = deliveries.Where(d => d.ScheduledAtUtc >= from);
        if (before is not null)
            deliveries = deliveries.Where(d => d.ScheduledAtUtc < before);
        if (filter.Kind is not null)
            deliveries = deliveries.Where(d => d.Kind == filter.Kind);
        if (filter.Status is not null)
            deliveries = deliveries.Where(d => d.Status == filter.Status);
        if (filter.Failure is not null)
            deliveries = deliveries.Where(d => db.DeliveryAttempts.Where(a => a.DeliveryId == d.Id && a.Failure != null)
                .OrderByDescending(a => a.Number).Select(a => a.Failure).FirstOrDefault() == filter.Failure);
        return deliveries;
    }

    // 最近一次得到此結果的時間。送出途中中斷的嘗試沒有結果，不列入。
    Task<DateTime?> LastAsync(SendOutcome outcome, CancellationToken ct) =>
        db.DeliveryAttempts.Where(a => a.Outcome == outcome && a.SettledAtUtc != null)
            .OrderByDescending(a => a.SettledAtUtc).Select(a => a.SettledAtUtc).FirstOrDefaultAsync(ct);

    // 依得到結果的順序，由新到舊合併連續未成功的嘗試。取得足夠的筆數就停止，不讀取更早的紀錄。
    async Task<IReadOnlyList<DeliveryOutage>> ListOutagesAsync(CancellationToken ct)
    {
        var outages = new List<DeliveryOutage>();
        DeliveryOutage? current = null;
        DateTime? accepted = null;
        var attempts = db.DeliveryAttempts.Where(a => a.SettledAtUtc != null).OrderByDescending(a => a.SettledAtUtc).ThenByDescending(a => a.Id)
            .Select(a => new { At = a.SettledAtUtc!.Value, a.Outcome }).AsAsyncEnumerable();
        await foreach (var attempt in attempts.WithCancellation(ct))
        {
            if (attempt.Outcome != SendOutcome.Sent)
            {
                current ??= new(attempt.At, attempt.At, 0, 0, accepted, StartKnown: true);
                current = attempt.Outcome == SendOutcome.NotSent
                    ? current with { FirstAtUtc = attempt.At, NotSent = current.NotSent + 1 }
                    : current with { FirstAtUtc = attempt.At, Unknown = current.Unknown + 1 };
                continue;
            }
            accepted = attempt.At;
            if (current is null)
                continue;
            outages.Add(current);
            current = null;
            if (outages.Count == MaxOutages)
                return outages;
        }
        // 最早的一段之前沒有觀測到接受。有升級前的嘗試時，中斷可能更早就開始
        if (current is not null)
            outages.Add(current with { StartKnown = !await db.Deliveries.AnyAsync(d => d.Attempts > db.DeliveryAttempts.Count(a => a.DeliveryId == d.Id), ct) });
        return outages;
    }
}
