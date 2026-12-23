using System.Security.Cryptography;
using System.Text;

namespace NextCueX.Host;

/// <summary>一個可存取服務的客戶端。只保留 token 的雜湊，避免原文出現在記憶體傾印或除錯輸出。</summary>
public sealed record ApiClient(string Name, bool CanWrite, byte[] TokenHash);

/// <summary>由設定載入的客戶端名單。設定有誤時拒絕啟動，不以較寬鬆的方式執行。</summary>
public sealed class ClientRegistry
{
    /// <summary>保留給匯入等非 token 操作，客戶端不可冒用。</summary>
    const string SystemName = "system";

    readonly List<ApiClient> _clients = [];

    // 讀取並驗證 NextCueX:Clients。錯誤訊息只提設定位置，不可帶入 token。
    public ClientRegistry(IConfiguration configuration)
    {
        foreach (var section in configuration.GetSection("NextCueX:Clients").GetChildren())
        {
            var name = section["Name"]?.Trim();
            if (string.IsNullOrEmpty(name))
                throw Invalid(section, "缺少 Name");
            if (name.Equals(SystemName, StringComparison.OrdinalIgnoreCase))
                throw Invalid(section, $"Name 不可使用保留名稱 {SystemName}");
            if (_clients.Any(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw Invalid(section, "Name 重複");

            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(ReadToken(section)));
            if (_clients.Any(c => c.TokenHash.AsSpan().SequenceEqual(hash)))
                throw Invalid(section, "token 與其他客戶端重複");

            var canWrite = section["Access"] switch
            {
                "ReadWrite" => true,
                "ReadOnly" => false,
                _ => throw Invalid(section, "Access 須為 ReadOnly 或 ReadWrite"),
            };
            _clients.Add(new(name, canWrite, hash));
        }
        if (_clients.Count == 0)
            throw new InvalidOperationException("未設定 NextCueX:Clients，拒絕啟動。");
    }

    // 以固定時間比對雜湊，避免從回應時間推測 token。
    public ApiClient? Find(string token)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return _clients.Find(c => CryptographicOperations.FixedTimeEquals(c.TokenHash, hash));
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
