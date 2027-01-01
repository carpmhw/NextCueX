using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NextCueX.Core;

/// <summary>REST、請求紀錄與歷程共用的 JSON 規則。</summary>
public static class TodoJson
{
    public static readonly JsonSerializerOptions Options = Create();

    // 建立獨立的設定，供本類別使用。
    static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Configure(options);
        options.MakeReadOnly(populateMissingResolver: true); // MCP SDK 不接受缺少型別解析器的設定
        return options;
    }

    // 套用共用規則：
    // - 拒絕未知欄位，否則 AI 拼錯欄位時期限會默默遺失。
    // - 省略 null，日後新增選填欄位時，舊請求的內容雜湊仍然相同。
    // - 中文不跳脫，讓資料庫內的 JSON 可直接以文字搜尋。
    public static void Configure(JsonSerializerOptions options)
    {
        options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        options.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        options.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
        options.Converters.Add(new EnumNameConverter<TodoStatus>());
        options.Converters.Add(new EnumNameConverter<TodoPriority>());
        options.Converters.Add(new EnumNameConverter<SummaryRange>());
        options.Converters.Add(new EnumNameConverter<ReviewRule>());
        options.Converters.Add(new EnumNameConverter<ReminderStatus>());
        options.Converters.Add(new EnumNameConverter<DeliveryKind>());
        options.Converters.Add(new EnumNameConverter<DeliveryStatus>());
        options.Converters.Add(new EnumNameConverter<SendOutcome>());
        options.Converters.Add(new EnumNameConverter<SendFailure>());
        options.Converters.Add(new EnumNameConverter<SkipReason>());
        options.Converters.Add(new EnumNameConverter<DayOfWeek>());
        options.Converters.Add(new MinuteConverter());
        options.Converters.Add(new EnumNameConverter<ClientAuth>());
        options.Converters.Add(new EnumNameConverter<ClientAccess>());
        options.Converters.Add(new EnumNameConverter<AuditAction>());
        options.Converters.Add(new EnumNameConverter<NotificationTestOutcome>());
    }

    // 將 JSON 錯誤轉成只含欄位路徑的訊息。原始訊息可能帶入內容或型別名稱，不直接回傳。
    public static TodoException ToTodoException(JsonException error) =>
        TodoException.Invalid($"JSON 內容或欄位無效，位置：{error.Path ?? "$"}");

    /// <summary>當地時間固定為 HH:mm。內建格式含秒，也接受多種寫法，同一個設定會有不同的表示方式。</summary>
    sealed class MinuteConverter : JsonConverter<TimeOnly>
    {
        // 與列舉相同，不合法時由序列化器補上欄位路徑。
        public override TimeOnly Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String && reader.GetString() is { Length: 5 } text
                && TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : throw new JsonException();

        // 輸出與讀取相同的格式。
        public override void Write(Utf8JsonWriter writer, TimeOnly value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString("HH:mm", CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// 只接受完整的列舉名稱。內建的 JsonStringEnumConverter 會將逗號分隔的名稱做位元組合，
    /// 例如把 "Someday,Done" 解讀為 Done，因此不使用。
    /// </summary>
    sealed class EnumNameConverter<T> : JsonConverter<T> where T : struct, Enum
    {
        // 不合法時拋出不帶訊息的例外，由序列化器補上欄位路徑，避免帶入輸入內容。
        public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String && reader.GetString() is { } name && Enum.GetNames<T>().Contains(name)
                ? Enum.Parse<T>(name)
                : throw new JsonException();

        // 輸出名稱，與讀取時接受的格式一致。
        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString());
    }
}
