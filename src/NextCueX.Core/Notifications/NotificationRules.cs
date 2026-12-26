using System.Net;
using System.Text.RegularExpressions;

namespace NextCueX.Core;

/// <summary>通知設定各欄位的規則。每個欄位各有代碼，訊息不帶入輸入值，避免誤貼的憑證流入日誌。</summary>
public static partial class NotificationRules
{
    /// <summary>可用 HTTP 連線的範圍，含 VPN 常用的 100.64.0.0/10。不含鏈路本地，雲端主機的中繼資料服務就在其中。</summary>
    static readonly IPNetwork[] TrustedRanges = [.. new[]
    {
        "127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "100.64.0.0/10", "::1/128", "fc00::/7",
    }.Select(range => IPNetwork.Parse(range))];

    // 判斷能否以 HTTP 傳送憑證。設定時檢查直接填寫的位址，連線時再檢查網域實際解析到的位址。
    public static bool IsTrusted(IPAddress address)
    {
        var actual = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return TrustedRanges.Any(range => range.Contains(actual));
    }

    // 整理成「協定、主機、有效埠」的根網址，兩個網址相同即為同一個目的地。
    // 先檢查原始文字，因為 Uri 會默默移除空的查詢、片段與換行。
    public static string CheckUrl(string? text)
    {
        text = text?.Trim() ?? "";
        if (text.IndexOfAny(['?', '#', '@', '\\']) >= 0 || text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
            || !Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.AbsolutePath != "/")
            throw Invalid("NOTIFY_URL_INVALID", "url 須為 http 或 https 的根網址，不含帳號密碼、路徑、查詢或片段。");
        if (url.Scheme == "http" && IPAddress.TryParse(url.Host, out var address) && !IsTrusted(address))
            throw Invalid("NOTIFY_URL_INVALID", "url 使用 http 時只能連到內網位址，其他位址須使用 https。");
        return new UriBuilder(url.Scheme, url.IdnHost, url.Port).Uri.GetLeftPart(UriPartial.Authority);
    }

    // 沿用 ntfy 的主題命名規則。
    public static string CheckTopic(string? topic) => topic is not null && TopicPattern().IsMatch(topic)
        ? topic : throw Invalid("NOTIFY_TOPIC_INVALID", "topic 只可使用英數字、- 與 _，最多 64 字元。");

    // 檢查新的憑證，空白代表未提供。只接受能直接放入標頭的字元，並拒絕畫面常用的遮罩文字。
    public static string? CheckCredential(string? value, string code, string name)
    {
        value = value?.Trim();
        return string.IsNullOrEmpty(value) ? null
            : CredentialPattern().IsMatch(value) ? value : throw Invalid(code, $"{name} 含有不支援的字元，請重新複製原始內容，不含標頭名稱。");
    }

    // 建立欄位內容不符規則的錯誤。
    public static TodoException Invalid(string code, string message) => new(TodoErrorKind.Validation, code, message);

    [GeneratedRegex(@"\A[-_A-Za-z0-9]{1,64}\z")]
    private static partial Regex TopicPattern();

    [GeneratedRegex(@"\A(?!\*+\z)[\x21-\x7E]{1,512}\z")]
    private static partial Regex CredentialPattern();
}
