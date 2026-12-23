using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NextCueX.Tests;

/// <summary>代替 Cloudflare 的公鑰網址，並自行簽發登入憑證，不使用服務所用的驗證函式庫。</summary>
public sealed class FakeCloudflare : HttpMessageHandler
{
    public const string Team = "example.cloudflareaccess.com";
    public const string Email = "me@example.com";
    public const string Audience = "aud-chatgpt-0123456789abcdef";

    readonly List<RSA> _keys = [RSA.Create(2048)];

    /// <summary>設為 true 時公鑰網址無法使用。</summary>
    public bool Down { get; set; }

    /// <summary>更換簽章金鑰。與 Cloudflare 相同，公鑰清單仍保留上一把。</summary>
    public void RotateKey() => _keys.Add(RSA.Create(2048));

    /// <summary>簽發憑證。欄位依 Cloudflare 文件，change 可改成不合法的內容，key 可改用其他金鑰簽章。</summary>
    public string Sign(string audience = Audience, Action<JsonObject>? change = null, RSA? key = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payload = new JsonObject
        {
            ["aud"] = new JsonArray(audience), ["email"] = Email, ["exp"] = now + 900, ["iat"] = now, ["nbf"] = now,
            ["iss"] = $"https://{Team}", ["type"] = "app", ["identity_nonce"] = "nonce", ["sub"] = "user-1", ["country"] = "TW",
        };
        change?.Invoke(payload);
        var content = $"{Encode($$"""{"alg":"RS256","kid":"key-{{_keys.Count}}","typ":"JWT"}""")}.{Encode(payload.ToJsonString())}";
        return $"{content}.{Encode((key ?? _keys[^1]).SignData(Encoding.ASCII.GetBytes(content), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}";
    }

    /// <summary>產生宣稱不需簽章的憑證。</summary>
    public string Unsigned()
    {
        var parts = Sign().Split('.');
        return $"{Encode("""{"alg":"none","typ":"JWT"}""")}.{parts[1]}.";
    }

    /// <summary>將 JSON 文字轉成 JWT 使用的 Base64URL。</summary>
    static string Encode(string text) => Encode(Encoding.UTF8.GetBytes(text));

    /// <summary>轉成 JWT 使用的 Base64URL，不含補位字元。</summary>
    static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>只回應文件記載的公鑰網址，其他位址一律視為錯誤。</summary>
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Down || request.RequestUri!.ToString() != $"https://{Team}/cdn-cgi/access/certs")
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var body = JsonSerializer.Serialize(new
        {
            keys = _keys.Select((key, i) => (Id: $"key-{i + 1}", Public: key.ExportParameters(false))).TakeLast(2)
                .Select(k => new { kid = k.Id, kty = "RSA", alg = "RS256", use = "sig", e = Encode(k.Public.Exponent!), n = Encode(k.Public.Modulus!) }),
        });
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
