namespace NextCueX.Core;

public enum TodoErrorKind { Validation, NotFound, Conflict }

/// <summary>可回報給呼叫端的規則錯誤。Code 供程式與 AI 判斷，Message 供人閱讀。</summary>
public sealed class TodoException(TodoErrorKind kind, string code, string message) : Exception(message)
{
    public TodoErrorKind Kind { get; } = kind;
    public string Code { get; } = code;

    // 建立輸入格式錯誤。訊息只可提欄位名稱與規則，不可帶入待辦內容，以免流入日誌。
    public static TodoException Invalid(string message) => new(TodoErrorKind.Validation, "VALIDATION_FAILED", message);
}
