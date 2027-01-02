using System.Security.Cryptography;
using System.Text;
using NextCueX.Core;

namespace NextCueX.Host;

/// <summary>依請求的憑證尋找啟用中的 Client。每次都讀取資料庫且不快取，停用、撤銷或到期才會在下一次請求生效。</summary>
public sealed class ClientRegistry(IClientStore store, TimeProvider clock)
{
    // 以固定時間比對雜湊，避免從回應時間推測 token。到期與不存在的結果相同，不向呼叫端透露原因。
    public async Task<Client?> FindAsync(string token, CancellationToken ct)
    {
        var hash = Encoding.ASCII.GetBytes(ClientToken.Hash(token));
        var now = clock.GetUtcNow().UtcDateTime;
        return (await store.ListAsync(ct)).FirstOrDefault(c => c.Enabled && !c.IsExpired(now) && c.TokenHash is not null
            && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(c.TokenHash), hash));
    }

    // 依已驗證簽章的登入憑證尋找 Client。AUD 與信箱須屬於同一個 Client；
    // 除了 Cloudflare 的登入政策，這裡再核對一次信箱，政策誤設時不致開放給他人。
    public async Task<Client?> FindAsync(IEnumerable<string> audiences, string? email, CancellationToken ct) =>
        (await store.ListAsync(ct)).FirstOrDefault(c => c.Enabled && c.Audience is not null && audiences.Contains(c.Audience)
            && c.Email!.Equals(email, StringComparison.OrdinalIgnoreCase));
}
