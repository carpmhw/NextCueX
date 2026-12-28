using NextCueX.Core;
using NextCueX.Infrastructure;

namespace NextCueX.Host;

/// <summary>部署設定中的 NextCueX:Clients。只在資料庫尚未初始化時匯入一次，之後不再使用。</summary>
public static class LegacyClients
{
    const string Key = "NextCueX:Clients";

    // 部署設定是否仍有客戶端。
    public static bool IsConfigured(IConfiguration configuration) => configuration.GetSection(Key).GetChildren().Any();

    // 匯入並回傳數量，先前已完成時回傳 null。整份名單驗證通過才會備份、升級與寫入。
    // allowEmpty 只在能由後台建立客戶端時為 true，而且只適用於全新的資料庫。既有資料庫沒有設定代表升級時遺漏，不可默默清空名單。
    public static int? Import(StoragePaths paths, TimeProvider clock, IConfiguration configuration, bool allowEmpty = false)
    {
        if (ClientImport.IsCompleted(paths))
            return null;
        var clients = Read(configuration, LocalTime.Now(clock).Utc);
        if (clients.Count == 0 && !(allowEmpty && !File.Exists(paths.Database)))
            throw new InvalidOperationException($"尚未初始化 Client，且未設定 {Key}，拒絕啟動。升級時請保留原有設定，全新安裝請啟用後台，或在主機執行 admin-init。");
        ClientImport.Complete(paths, clock, clients, AuditAction.ImportClients);
        return clients.Count;
    }

    // 讀取並驗證全部客戶端。錯誤訊息只提設定位置，不可帶入 token。
    static List<Client> Read(IConfiguration configuration, DateTime nowUtc)
    {
        var loginAvailable = new CloudflareTeam(configuration).Domain is not null;
        var clients = new List<Client>();
        foreach (var section in configuration.GetSection(Key).GetChildren())
        {
            var (audience, email) = (section["CloudflareAudience"]?.Trim(), section["CloudflareEmail"]?.Trim());
            var login = !string.IsNullOrEmpty(audience) || !string.IsNullOrEmpty(email);
            // 與 token 並存時無法單獨撤銷其中一種，因此拒絕。
            if (login && (!string.IsNullOrEmpty(section["Token"]) || !string.IsNullOrEmpty(section["TokenFile"])))
                throw Invalid(section, "Cloudflare 登入與 token 只能擇一，請分成兩個客戶端");
            ClientAccess access = section["Access"] switch
            {
                "ReadWrite" => ClientAccess.ReadWrite,
                "ReadOnly" => ClientAccess.ReadOnly,
                _ => throw Invalid(section, "Access 須為 ReadOnly 或 ReadWrite"),
            };
            ClientSettings settings;
            try
            {
                settings = ClientRules.Check(new(section["Name"], login ? ClientAuth.Cloudflare : ClientAuth.Bearer, access, audience, email), clients, loginAvailable);
            }
            catch (TodoException error)
            {
                throw Invalid(section, error.Message.TrimEnd('。')); // 補上設定位置，否則無法得知是哪一組
            }
            var hash = login ? null : ClientToken.Hash(ReadToken(section));
            if (hash is not null && clients.Any(c => c.TokenHash == hash))
                throw Invalid(section, "token 與其他客戶端重複");
            clients.Add(Client.Create(settings, hash, nowUtc));
        }
        return clients;
    }

    // 從設定值或 secret 檔取得 token。兩者並存時無法判斷何者有效，因此拒絕。
    static string ReadToken(IConfigurationSection section)
    {
        var (value, file) = (section["Token"], section["TokenFile"]);
        if (!string.IsNullOrEmpty(value) && !string.IsNullOrEmpty(file))
            throw Invalid(section, "Token 與 TokenFile 只能擇一");
        if (!string.IsNullOrEmpty(file))
        {
            try
            {
                value = File.ReadAllText(file);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw Invalid(section, "無法讀取 TokenFile 指定的檔案");
            }
        }
        return string.IsNullOrWhiteSpace(value) ? throw Invalid(section, "缺少 token") : value.Trim();
    }

    // 建立指出設定位置的錯誤。
    static InvalidOperationException Invalid(IConfigurationSection section, string reason) =>
        new($"{section.Path} 設定有誤：{reason}。");
}
