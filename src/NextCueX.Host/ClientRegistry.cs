using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using NextCueX.Core;

namespace NextCueX.Host;

/// <summary>
/// 一個可存取服務的客戶端，以 token 或 Cloudflare 登入其中一種方式識別。
/// 只保留 token 的雜湊，避免原文出現在記憶體傾印或除錯輸出。
/// </summary>
public sealed record ApiClient(string Name, bool CanWrite, byte[]? TokenHash, string? CloudflareAudience, string? CloudflareEmail);

/// <summary>由設定載入的客戶端名單。設定有誤時拒絕啟動，不以較寬鬆的方式執行。</summary>
public sealed class ClientRegistry
{
    readonly List<ApiClient> _clients = [];

    /// <summary>Cloudflare 團隊網域。沒有客戶端使用 Cloudflare 登入時為 null，代表未啟用。</summary>
    public string? CloudflareTeam { get; }

    public IEnumerable<string> CloudflareAudiences => _clients.Select(c => c.CloudflareAudience).OfType<string>();

    // 讀取並驗證 NextCueX:Clients。錯誤訊息只提設定位置，不可帶入 token。
    public ClientRegistry(IConfiguration configuration)
    {
        foreach (var section in configuration.GetSection("NextCueX:Clients").GetChildren())
        {
            var name = section["Name"]?.Trim();
            if (string.IsNullOrEmpty(name))
                throw Invalid(section, "缺少 Name");
            if (name.Equals(TaskEvent.SystemClient, StringComparison.OrdinalIgnoreCase))
                throw Invalid(section, $"Name 不可使用保留名稱 {TaskEvent.SystemClient}");
            if (_clients.Any(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw Invalid(section, "Name 重複");

            var (audience, email) = ReadCloudflare(section);
            // 每個 Access 應用程式只對應一個客戶端，登入憑證沒有其他可分辨客戶端的內容。
            if (audience is not null && CloudflareAudiences.Contains(audience))
                throw Invalid(section, "CloudflareAudience 與其他客戶端重複");
            var hash = audience is null ? SHA256.HashData(Encoding.UTF8.GetBytes(ReadToken(section))) : null;
            if (hash is not null && _clients.Any(c => c.TokenHash.AsSpan().SequenceEqual(hash)))
                throw Invalid(section, "token 與其他客戶端重複");

            var canWrite = section["Access"] switch
            {
                "ReadWrite" => true,
                "ReadOnly" => false,
                _ => throw Invalid(section, "Access 須為 ReadOnly 或 ReadWrite"),
            };
            _clients.Add(new(name, canWrite, hash, audience, email));
        }
        if (_clients.Count == 0)
            throw new InvalidOperationException("未設定 NextCueX:Clients，拒絕啟動。");
        if (!CloudflareAudiences.Any())
            return;
        // 限定網域，避免填錯時信任其他人簽發的憑證。
        CloudflareTeam = configuration["NextCueX:CloudflareTeam"]?.Trim();
        if (CloudflareTeam is null || !Regex.IsMatch(CloudflareTeam, @"^[a-z0-9-]+\.cloudflareaccess\.com\z"))
            throw new InvalidOperationException("NextCueX:CloudflareTeam 設定有誤：須為 <團隊名稱>.cloudflareaccess.com。");
    }

    // 以固定時間比對雜湊，避免從回應時間推測 token。
    public ApiClient? Find(string token)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return _clients.Find(c => c.TokenHash is not null && CryptographicOperations.FixedTimeEquals(c.TokenHash, hash));
    }

    // 依已驗證的登入憑證尋找客戶端。除了 Cloudflare 的登入政策，這裡再核對一次信箱，政策誤設時不致開放給他人。
    public ApiClient? Find(IEnumerable<string> audiences, string? email) => _clients.Find(c =>
        c.CloudflareAudience is not null && audiences.Contains(c.CloudflareAudience)
        && c.CloudflareEmail!.Equals(email, StringComparison.OrdinalIgnoreCase));

    // 讀取 Cloudflare 登入設定，未使用時回傳 null。與 token 並存時無法單獨撤銷其中一種，因此拒絕。
    static (string? Audience, string? Email) ReadCloudflare(IConfigurationSection section)
    {
        var (audience, email) = (section["CloudflareAudience"]?.Trim(), section["CloudflareEmail"]?.Trim());
        if (string.IsNullOrEmpty(audience) && string.IsNullOrEmpty(email))
            return default;
        if (string.IsNullOrEmpty(audience) || string.IsNullOrEmpty(email))
            throw Invalid(section, "CloudflareAudience 與 CloudflareEmail 須同時設定");
        if (!string.IsNullOrEmpty(section["Token"]) || !string.IsNullOrEmpty(section["TokenFile"]))
            throw Invalid(section, "Cloudflare 登入與 token 只能擇一，請分成兩個客戶端");
        return (audience, email);
    }

    // 從設定值或 secret 檔取得 token。兩者並存時無法判斷何者有效，因此拒絕。
    static string ReadToken(IConfigurationSection section)
    {
        var (value, file) = (section["Token"], section["TokenFile"]);
        if (!string.IsNullOrEmpty(value) && !string.IsNullOrEmpty(file))
            throw Invalid(section, "Token 與 TokenFile 只能擇一");
        if (!string.IsNullOrEmpty(file))
        {
            if (!File.Exists(file))
                throw Invalid(section, "找不到 TokenFile 指定的檔案");
            value = File.ReadAllText(file);
        }
        return string.IsNullOrWhiteSpace(value) ? throw Invalid(section, "缺少 token") : value.Trim();
    }

    // 建立指出設定位置的啟動錯誤。
    static InvalidOperationException Invalid(IConfigurationSection section, string reason) =>
        new($"{section.Path} 設定有誤：{reason}。");
}
