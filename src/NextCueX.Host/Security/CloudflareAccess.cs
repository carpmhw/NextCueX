using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace NextCueX.Host;

public static class CloudflareAccess
{
    public const string Header = "Cf-Access-Jwt-Assertion";

    // 註冊 Cloudflare Access 登入憑證的驗證。這裡只確認憑證真偽，對應到哪個客戶端由 TokenAuthentication 決定。
    // 登入流程由 Cloudflare 處理，本服務不簽發也不保存任何登入狀態。
    public static AuthenticationBuilder AddCloudflareAccess(this AuthenticationBuilder builder)
    {
        builder.AddJwtBearer(TokenAuthentication.CloudflareScheme);
        builder.Services.AddOptions<JwtBearerOptions>(TokenAuthentication.CloudflareScheme).PostConfigure<CloudflareTeam>((options, team) =>
        {
            if (team.Domain is null)
                return; // 未啟用時 TokenAuthentication 不會使用此驗證
            var issuer = $"https://{team.Domain}";
            // 只有 Cloudflare 的公鑰網址，沒有完整的 OpenID 探索文件，因此自行指定讀取方式。
            options.ConfigurationManager = new ConfigurationManager<OpenIdConnectConfiguration>($"{issuer}/cdn-cgi/access/certs", new KeyReader(),
                new HttpDocumentRetriever(new HttpClient(options.BackchannelHttpHandler ?? new SocketsHttpHandler()) { Timeout = TimeSpan.FromSeconds(10) }));
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new()
            {
                ValidIssuer = issuer,
                // AUD 可由後台隨時變更，而此設定只在啟動時建立一次。改由 TokenAuthentication 逐次以 AUD 與信箱核對資料庫，沒有相符的 Client 就拒絕。
                ValidateAudience = false,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                ClockSkew = TimeSpan.FromSeconds(30),
            };
            options.Events = new()
            {
                OnMessageReceived = context =>
                {
                    context.Token = context.Request.Headers[Header];
                    return Task.CompletedTask;
                },
                // 無法取得公鑰時也視為未登入，而非伺服器錯誤。只記錄錯誤類型，訊息可能含憑證內容。
                OnAuthenticationFailed = context =>
                {
                    context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(CloudflareAccess))
                        .LogWarning("Cloudflare 登入憑證未通過驗證：{Reason}", context.Exception.GetType().Name);
                    context.Fail("Cloudflare 登入憑證無效");
                    return Task.CompletedTask;
                },
            };
        });
        return builder;
    }

    /// <summary>將 Cloudflare 的公鑰清單轉成驗證函式庫使用的設定。快取與換金鑰時的更新由函式庫處理。</summary>
    sealed class KeyReader : IConfigurationRetriever<OpenIdConnectConfiguration>
    {
        // 讀取公鑰清單。
        public async Task<OpenIdConnectConfiguration> GetConfigurationAsync(string address, IDocumentRetriever retriever, CancellationToken cancel)
        {
            var configuration = new OpenIdConnectConfiguration();
            foreach (var key in new JsonWebKeySet(await retriever.GetDocumentAsync(address, cancel)).GetSigningKeys())
                configuration.SigningKeys.Add(key);
            return configuration;
        }
    }
}
