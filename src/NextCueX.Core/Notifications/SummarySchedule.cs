using System.Globalization;

namespace NextCueX.Core;

/// <summary>一次排定的時段。Day 為原定的當地日期，跨過午夜才送出時仍以它決定內容與投遞鍵。</summary>
public sealed record SummarySlot(DateOnly Day, DateTime AtUtc);

/// <summary>
/// 計算摘要的時段。背景排程、後台預告與系統總覽共用，三者才會一致。
/// 是否已處理只看投遞鍵，因此更改時間、重新啟動或略過空報之後都不會重建同一期。
/// </summary>
public sealed class SummarySchedule(ISummaryStore store, INotificationStore channels, NotificationOptions options)
{
    /// <summary>錯過這段時間就略過，避免下午才收到早報。</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(4);

    /// <summary>由昨天起檢查的天數。週報改到較晚的星期時，本週已處理，下一個時段最遠在 13 天後。</summary>
    const int Days = 16;

    // 一個日期的投遞鍵，格式與舊版本相同，升級當天才不會重送。
    public static string KeyOf(DeliveryKind kind, DateOnly day) =>
        $"{kind.ToString().ToLowerInvariant()}-{day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";

    // 列出仍在補送期限內、且排定時刻不晚於 until 的時段，依先後排列，並區分期別是否已處理。
    // 建立投遞時須在同一個交易內呼叫。
    public async Task<(IReadOnlyList<SummarySlot> Open, IReadOnlyList<SummarySlot> Handled)> ListAsync(
        DeliveryKind kind, SummaryPlan plan, DateTime nowUtc, DateTime until, CancellationToken ct)
    {
        if (!plan.Enabled)
            return ([], []);
        var yesterday = LocalTime.DateIn(nowUtc, LocalTime.Default).AddDays(-1); // 深夜的時段可能跨過午夜才恢復
        var slots = Enumerable.Range(0, Days).Select(yesterday.AddDays).Where(day => plan.Days.Contains(day.DayOfWeek))
            .Select(day => new SummarySlot(day, plan.AtUtc(day))).Where(s => s.AtUtc <= until && nowUtc < s.AtUtc + Window).ToArray();
        if (slots.Length == 0)
            return ([], []);

        // 週報以週為期別，同一週的任何一天送過都算，改星期後才不會重送
        IEnumerable<string> PeriodKeys(SummarySlot slot) => kind == DeliveryKind.Weekly
            ? Enumerable.Range(0, 7).Select(i => KeyOf(kind, SummaryMessage.WeekOf(slot.Day).AddDays(i))) : [KeyOf(kind, slot.Day)];
        var existing = await store.FindKeysAsync([.. slots.SelectMany(PeriodKeys).Distinct()], ct);
        var handled = slots.ToLookup(slot => PeriodKeys(slot).Any(existing.Contains));
        return ([.. handled[false]], [.. handled[true]]);
    }

    // 查詢各摘要的下一個時段，不建立投遞也不連線。
    public async Task<NextSummaries> GetNextSummariesAsync(DateTime asOfUtc, CancellationToken ct)
    {
        var enabled = (await channels.GetAsync(ct)).Enabled;
        var settings = await store.GetAsync(ct);
        var items = new List<NextSummary>();
        foreach (var kind in SummarySettings.Kinds)
        {
            var plan = settings.PlanOf(kind);
            var (open, handled) = enabled && !options.Isolated ? await ListAsync(kind, plan, asOfUtc, DateTime.MaxValue, ct) : ([], []);
            var next = open.Count > 0 ? open[0].AtUtc : (DateTime?)null;
            items.Add(new(kind, plan.Enabled, next, next <= asOfUtc, handled.Any(s => s.AtUtc > asOfUtc)));
        }
        return new(asOfUtc, LocalTime.Default.Id, enabled, options.Isolated, items);
    }
}
