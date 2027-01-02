using System.Globalization;
using System.Net.Mail;

namespace NextCueX.Core;

public static class ClientRules
{
    // 驗證設定並回傳整理過的內容。others 不含正在修改的 Client，否則會與自己重複。
    // 每種錯誤各有代碼，畫面才能指出是哪個欄位。訊息不帶入輸入值，避免誤貼的憑證流入日誌。
    public static ClientSettings Check(ClientSettings settings, IEnumerable<Client> others, bool loginAvailable)
    {
        var name = settings.Name?.Trim() ?? "";
        if (new StringInfo(name).LengthInTextElements is < 1 or > 100)
            throw Invalid("CLIENT_NAME_INVALID", "name 去空白後須為 1 至 100 字。");
        if (Client.Key(name) == Client.Key(TaskEvent.SystemClient))
            throw Invalid("CLIENT_NAME_INVALID", $"name 不可使用保留名稱 {TaskEvent.SystemClient}。");
        if (others.Any(c => c.NameKey == Client.Key(name)))
            throw Taken("CLIENT_NAME_TAKEN", "name 與其他 Client 重複，不分大小寫。");

        var (purpose, device) = (CheckNote(settings.Purpose, "purpose"), CheckNote(settings.Device, "device"));

        var (audience, email) = (settings.Audience?.Trim() ?? "", settings.Email?.Trim() ?? "");
        var access = settings.Access ?? ClientAccess.ReadOnly;
        if (settings.Auth == ClientAuth.Bearer)
        {
            return audience.Length == 0 && email.Length == 0
                ? new(name, ClientAuth.Bearer, access, Purpose: purpose, Device: device)
                : throw Invalid("CLIENT_AUTH_INVALID", "auth 為 Bearer 時不可設定 audience 與 email，請分成兩個 Client。");
        }
        if (settings.Auth != ClientAuth.Cloudflare)
            throw Invalid("CLIENT_AUTH_INVALID", "auth 須為 Bearer 或 Cloudflare。");

        if (!loginAvailable)
            throw Invalid("CLOUDFLARE_TEAM_MISSING", "須先在部署設定填寫 NextCueX:CloudflareTeam，才能使用 Cloudflare 登入。");
        if (audience.Length is 0 or > 200)
            throw Invalid("CLIENT_AUDIENCE_INVALID", "audience 為必填，須為 Access 應用程式的 AUD。");
        // 登入憑證沒有其他可分辨 Client 的內容，因此每個 Access 應用程式只對應一個。
        if (others.Any(c => c.Audience == audience))
            throw Taken("CLIENT_AUDIENCE_TAKEN", "audience 已由其他 Client 使用。");
        if (!MailAddress.TryCreate(email, out var address) || address.Address != email)
            throw Invalid("CLIENT_EMAIL_INVALID", "email 為必填，須為一個完整的信箱。");
        return new(name, ClientAuth.Cloudflare, access, audience, email, purpose, device);
    }

    // 解析新 token 的期限，未提供時沒有期限。已過的時間多半是填錯，接受的話新 token 一產生就無法使用。
    public static DateTime? CheckExpiry(string? expiresAt, DateTime nowUtc) =>
        LocalTime.ParseInstant(expiresAt, "expiresAt") is { } at
            ? at > nowUtc ? at : throw Invalid("CLIENT_EXPIRY_INVALID", "expiresAt 須晚於現在。")
            : null;

    // 整理備註，空白視為沒有填寫。
    static string? CheckNote(string? note, string field)
    {
        var text = note?.Trim() ?? "";
        return new StringInfo(text).LengthInTextElements > 100
            ? throw Invalid($"CLIENT_{field.ToUpperInvariant()}_INVALID", $"{field} 最多 100 字。")
            : text.Length == 0 ? null : text;
    }

    // 建立欄位內容不符規則的錯誤。
    static TodoException Invalid(string code, string message) => new(TodoErrorKind.Validation, code, message);

    // 建立與既有資料重複的錯誤。
    static TodoException Taken(string code, string message) => new(TodoErrorKind.Conflict, code, message);
}
