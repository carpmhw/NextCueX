using System.Security.Cryptography;
using System.Text;

namespace NextCueX.Core;

/// <summary>Bearer token 的產生與雜湊。token 為高強度亂數，不需要密碼用的慢速雜湊。</summary>
public static class ClientToken
{
    // 產生新 token，格式與 openssl rand -hex 32 相同。
    public static string New() => RandomNumberGenerator.GetHexString(64, lowercase: true);

    // 轉成儲存與比對用的雜湊。
    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
