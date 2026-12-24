using System.Globalization;
using System.Text.RegularExpressions;

namespace NextCueX.Core;

/// <summary>當地日期與 UTC 的換算，以及日期輸入的驗證。</summary>
public static partial class LocalTime
{
    public static readonly TimeZoneInfo Default = TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");

    // 指定 UTC 時刻在該時區的日期。
    public static DateOnly DateIn(DateTime utc, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, zone));

    // 該時區某日零時對應的 UTC。部分時區的日光節約從零時開始，當日沒有零時，改取一小時後。
    public static DateTime StartOfDayUtc(DateOnly date, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(TimeOnly.MinValue);
        return TimeZoneInfo.ConvertTimeToUtc(zone.IsInvalidTime(local) ? local.AddHours(1) : local, zone);
    }

    // 目前時刻與服務時區的日期。截到整秒，讓首次回應與日後讀取的內容一致。
    public static (DateTime Utc, DateOnly Today) Now(TimeProvider clock)
    {
        var utc = clock.GetUtcNow().UtcDateTime;
        utc = utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerSecond));
        return (utc, DateIn(utc, Default));
    }

    // 將服務時區的起訖日換成 UTC 界線，迄日當天包含在內。
    public static (DateTime? From, DateTime? Before) RangeUtc(DateOnly? from, DateOnly? to, string fromField = "from", string toField = "to") =>
        (CheckRange(from, fromField) is { } start ? StartOfDayUtc(start, Default) : null,
            CheckRange(to, toField) is { } end ? StartOfDayUtc(end.AddDays(1), Default) : null);

    // 固定中文星期，不依主機語系，讓使用者與 AI 核對日期時看到一致的寫法。
    public static string Weekday(DateOnly date) => "週" + "日一二三四五六"[(int)date.DayOfWeek];

    // 限制年份，避免極端日期在換算隔日或時區時溢位而變成伺服器錯誤。
    public static DateOnly? CheckRange(DateOnly? date, string field) =>
        date is { Year: < 1970 or > 9000 } ? throw TodoException.Invalid($"{field} 的年份須在 1970 至 9000 之間。") : date;

    // 解析必須含時差的精確時間。DateTimeOffset 會替缺少時差的輸入套用主機時區，因此先檢查格式。
    public static DateTime? ParseInstant(string? text, string field)
    {
        if (text is null)
            return null;
        if (!InstantPattern().IsMatch(text) || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, out var value))
            throw TodoException.Invalid($"{field} 須為含時差的時間，精確到秒，例如 2026-12-23T09:00:00+08:00。");
        CheckRange(DateOnly.FromDateTime(value.DateTime), field);
        return value.UtcDateTime;
    }

    // 接受小數秒為零的寫法，因為 JavaScript 的 toISOString 固定輸出 .000Z。
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.0+)?)?(Z|[+-]\d{2}:\d{2})$")]
    private static partial Regex InstantPattern();

    // 依 IANA 名稱取得時區。
    public static TimeZoneInfo FindZone(string id) =>
        TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) && zone.HasIanaId
            ? zone
            : throw TodoException.Invalid("timeZone 須為 IANA 時區名稱，例如 Asia/Taipei。");
}
