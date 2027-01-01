using System.Globalization;

namespace NextCueX.Core;

/// <summary>摘要通知的文字，正式通知與試送共用，兩者的格式才會一致。</summary>
public static class SummaryMessage
{
    const int MaxTitles = 5;

    // 報別的顯示名稱，不是摘要的類型視為無效輸入。
    public static string NameOf(DeliveryKind kind) => kind switch
    {
        DeliveryKind.Daily => "早報",
        DeliveryKind.Weekly => "週報",
        DeliveryKind.Evening => "晚間回顧",
        _ => throw TodoException.Invalid("kind 須為 Daily、Weekly 或 Evening。"),
    };

    // 組成標題與內容，只含日期、分類、筆數與待辦標題。groups 只列有事項的分組。
    public static (string Title, string Message) Compose(DeliveryKind kind, DateOnly from, DateOnly to, IReadOnlyList<(string Label, IReadOnlyList<string> Titles)> groups) =>
        ($"{NameOf(kind)} {(kind == DeliveryKind.Weekly ? $"{Day(from)}–{Day(to)}" : $"{Day(from)} {LocalTime.Weekday(from)}")}",
            groups.Count > 0 ? string.Join('\n', groups.Select(g => $"【{g.Label}】{g.Titles.Count} 筆\n{Lines(g.Titles, MaxTitles)}"))
            : kind == DeliveryKind.Evening ? "當日沒有完成、逾期或到期的事項" : "目前沒有待處理的事項");

    // 試送的固定假資料。標題與內容都註明，避免誤認為實際待辦。
    public static (string Title, string Message) Sample(DeliveryKind kind, DateOnly today)
    {
        var (from, to) = PeriodOf(kind, today);
        var (title, message) = Compose(kind, from, to, kind == DeliveryKind.Evening
            ? [("當日完成", ["模擬事項一", "模擬事項二"]), ("當日到期未完成", ["模擬事項三"])] : [("逾期", ["模擬事項一"]), ("期間內到期", ["模擬事項二", "模擬事項三"])]);
        return ($"【測試】{title}", $"以下為模擬內容，不是實際的待辦。\n{message}");
    }

    // 排定日期對應的內容期間：週報為下一個週一至週日，其餘為當天。
    public static (DateOnly From, DateOnly To) PeriodOf(DeliveryKind kind, DateOnly day)
    {
        if (kind != DeliveryKind.Weekly)
            return (day, day);
        var monday = WeekOf(day).AddDays(7);
        return (monday, monday.AddDays(6));
    }

    // 該日所在週的週一。
    public static DateOnly WeekOf(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    // 逐行列出，超過上限時只說明剩餘筆數。
    public static string Lines(IReadOnlyList<string> items, int limit) =>
        string.Join('\n', items.Take(limit).Select(item => $"・{item}")) + (items.Count > limit ? $"\n…另有 {items.Count - limit} 筆" : "");

    // 通知中的日期不含年份，方便在手機上閱讀。
    static string Day(DateOnly date) => date.ToString("M/d", CultureInfo.InvariantCulture);
}
