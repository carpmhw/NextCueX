using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using NextCueX.Core;

namespace NextCueX.Host;

/// <summary>驗證 Cloudflare 登入或 Bearer token，並將客戶端名稱與權限放入使用者身分。後續邏輯不分驗證方式。</summary>
public sealed class TokenAuthentication(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder,
    ClientRegistry clients, CloudflareTeam team)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Bearer";
    public const string CloudflareScheme = "Cloudflare";
    public const string WriteRole = "write";

    // 登入無法對應到客戶端時改看 token，因為以服務憑證通過 Cloudflare 的客戶端沒有帳號，須靠 token 識別。
    // 失敗原因不分「未提供」與「錯誤」以外的細節，避免協助猜測。
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (team.Domain is not null && Request.Headers.ContainsKey(CloudflareAccess.Header)
            && (await Context.AuthenticateAsync(CloudflareScheme)).Principal is { } user)
        {
            if (await clients.FindAsync(user.FindAll("aud").Select(c => c.Value), user.FindFirstValue("email"), Context.RequestAborted) is { } remote)
                return Success(remote);
            Logger.LogWarning("Cloudflare 登入憑證有效，但沒有 AUD 與信箱都相符的啟用中 Client");
        }

        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return AuthenticateResult.NoResult();
        if (await clients.FindAsync(header["Bearer ".Length..].Trim(), Context.RequestAborted) is not { } client)
            return AuthenticateResult.Fail("token 無效");
        return Success(client);
    }

    // 建立含客戶端名稱、編號與權限的身分，不帶入登入憑證的其他內容。
    AuthenticateResult Success(Client client)
    {
        var identity = new ClaimsIdentity([new(ClaimTypes.Name, client.Name), new(ClaimTypes.NameIdentifier, $"{client.Id}")], Scheme.Name);
        if (client.Access == ClientAccess.ReadWrite)
            identity.AddClaim(new(ClaimTypes.Role, WriteRole));
        return AuthenticateResult.Success(new(new ClaimsPrincipal(identity), Scheme.Name));
    }

    // 回 401 並附上標準標頭，讓客戶端知道應使用的驗證方式。
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = "Bearer";
        return WriteAsync(StatusCodes.Status401Unauthorized, "UNAUTHORIZED", "缺少或無效的登入或 Bearer token。");
    }

    // 回 403，表示身分有效但只有讀取權限。
    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) =>
        WriteAsync(StatusCodes.Status403Forbidden, "FORBIDDEN", "此客戶端只有讀取權限。");

    // 使用與其他錯誤相同的格式，方便 AI 判斷。
    Task WriteAsync(int status, string code, string message)
    {
        Response.StatusCode = status;
        return Response.WriteAsJsonAsync(new ErrorBody(code, message));
    }
}
