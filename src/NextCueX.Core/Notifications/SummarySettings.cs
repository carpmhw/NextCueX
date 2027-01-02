namespace NextCueX.Core;

/// <summary>部署設定中的舊開關。只在後台尚未儲存過摘要排程時使用，因此延後到確認沒有偏好時才解析。</summary>
public sealed record SummaryDefaults(bool Daily = false, bool Weekly = false);

/// <summary>
/// 一種報別的排程，時間為服務時區。WeekendTime 為週六與週日的時間，省略時與 Time 相同；週報每週只有一天，不使用這一欄。
/// 必填欄位由 JSON 反序列化檢查，漏填時才不會被當成零時或關閉。
/// </summary>
public sealed record SummaryPlan
{
    public required bool Enabled { get; init; }
    public required IReadOnlyList<DayOfWeek> Days { get; init; }
    public required TimeOnly Time { get; init; }
    public TimeOnly? WeekendTime { get; init; }

    /// <summary>沒有任何事項時不送出，該期別視為已處理。</summary>
    public required bool SkipEmpty { get; init; }

    // 指定日期的排定時刻。
    public DateTime AtUtc(DateOnly day) => TimeZoneInfo.ConvertTimeToUtc(
        day.ToDateTime(day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? WeekendTime ?? Time : Time), LocalTime.Default);

    // 完整描述所有欄位，同時用於操作紀錄與判斷是否有變更。
    public string Describe()
    {
        var days = Days.Count > 0 ? "週" + string.Concat(Days.Select(d => "日一二三四五六"[(int)d])) : "未選星期";
        var time = WeekendTime is { } weekend ? $"平日 {Time:HH\\:mm}，週末 {weekend:HH\\:mm}" : $"{Time:HH\\:mm}";
        return $"{(Enabled ? "啟用" : "停用")}，{days}，{time}，{(SkipEmpty ? "略過空報" : "空報照送")}";
    }
}

/// <summary>三種摘要的排程，只有一筆。首次儲存後以資料庫為唯一來源，部署設定的舊開關不再作用。</summary>
public sealed class SummarySettings
{
    /// <summary>屬於摘要的投遞類型，依顯示順序排列。</summary>
    public static readonly IReadOnlyList<DeliveryKind> Kinds = [DeliveryKind.Daily, DeliveryKind.Weekly, DeliveryKind.Evening];

    static readonly IReadOnlyList<DayOfWeek> Everyday =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday];

    public int Id { get; private set; } = 1;
    public SummaryPlan Daily { get; private set; } = new() { Enabled = false, Days = Everyday, Time = new(8, 0), WeekendTime = new(8, 0), SkipEmpty = false };
    public SummaryPlan Weekly { get; private set; } = new() { Enabled = false, Days = [DayOfWeek.Sunday], Time = new(20, 0), SkipEmpty = false };
    public SummaryPlan Evening { get; private set; } = new() { Enabled = false, Days = Everyday, Time = new(20, 0), WeekendTime = new(20, 0), SkipEmpty = false };

    /// <summary>0 代表尚未在後台儲存，目前為部署設定的內容。</summary>
    public int Version { get; private set; }

    // 沒有儲存過偏好時的內容，與舊版本的固定時間相同。
    public static SummarySettings From(SummaryDefaults defaults)
    {
        var settings = new SummarySettings();
        settings.Daily = settings.Daily with { Enabled = defaults.Daily };
        settings.Weekly = settings.Weekly with { Enabled = defaults.Weekly };
        return settings;
    }

    // 取得指定報別的排程，不是摘要的類型視為無效輸入。
    public SummaryPlan PlanOf(DeliveryKind kind) => kind switch
    {
        DeliveryKind.Daily => Daily,
        DeliveryKind.Weekly => Weekly,
        DeliveryKind.Evening => Evening,
        _ => throw TodoException.Invalid("kind 須為 Daily、Weekly 或 Evening。"),
    };

    // 套用變更並回傳操作紀錄的摘要，未提供的報別維持原值。全部檢查通過後才修改。
    // 第一次儲存時內容可以相同，代表改由後台管理。
    public string Apply(UpdateSummaries command)
    {
        var daily = command.Daily is null ? Daily : Check(command.Daily, DeliveryKind.Daily);
        var weekly = command.Weekly is null ? Weekly : Check(command.Weekly, DeliveryKind.Weekly);
        var evening = command.Evening is null ? Evening : Check(command.Evening, DeliveryKind.Evening);
        (DeliveryKind Kind, SummaryPlan Old, SummaryPlan New)[] plans = [(DeliveryKind.Daily, Daily, daily), (DeliveryKind.Weekly, Weekly, weekly), (DeliveryKind.Evening, Evening, evening)];
        var changes = plans.Where(p => p.Old.Describe() != p.New.Describe()).Select(p => $"{SummaryMessage.NameOf(p.Kind)}：{p.New.Describe()}").ToArray();
        if (changes.Length == 0 && Version > 0)
            throw TodoException.Invalid("沒有任何變更。");
        (Daily, Weekly, Evening) = (daily, weekly, evening);
        Version++;
        return $"版本 {Version}；{(changes.Length > 0 ? string.Join('；', changes) : "沿用部署設定的內容")}";
    }

    // 檢查並整理成固定順序，從週一開始。
    static SummaryPlan Check(SummaryPlan plan, DeliveryKind kind)
    {
        var weekly = kind == DeliveryKind.Weekly;
        if (plan.Days is null)
            throw TodoException.Invalid("days 不可為 null。");
        var days = plan.Days.Distinct().OrderBy(d => ((int)d + 6) % 7).ToArray();
        if ((plan.Enabled && days.Length == 0) || (weekly && days.Length > 1))
            throw new TodoException(TodoErrorKind.Validation, "SUMMARY_DAYS_INVALID",
                weekly ? "週報須選擇每週的其中一天。" : $"啟用{SummaryMessage.NameOf(kind)}時，至少要選擇一天。");
        if (weekly && plan.WeekendTime is not null)
            throw TodoException.Invalid("週報只有一個時間，不可提供 weekendTime。");
        return plan with { Days = days, WeekendTime = weekly ? null : plan.WeekendTime ?? plan.Time };
    }
}
