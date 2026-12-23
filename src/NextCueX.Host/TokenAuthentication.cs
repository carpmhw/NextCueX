using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace NextCueX.Host;

/// <summary>驗證 Bearer token，並將客戶端名稱與權限放入使用者身分。</summary>
public sealed class TokenAuthentication(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, ClientRegistry clients)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Bearer";
    public const string WriteRole = "write";

    // 失敗原因不分「未提供」與「錯誤」以外的細節，避免協助猜測。
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(AuthenticateResult.NoResult());
        if (clients.Find(header["Bearer ".Length..].Trim()) is not { } client)
            return Task.FromResult(AuthenticateResult.Fail("token 無效"));

        var identity = new ClaimsIdentity([new(ClaimTypes.Name, client.Name)], Scheme.Name);
        if (client.CanWrite)
            identity.AddClaim(new(ClaimTypes.Role, WriteRole));
        return Task.FromResult(AuthenticateResult.Success(new(new ClaimsPrincipal(identity), Scheme.Name)));
    }

    // 回 401 並附上標準標頭，讓客戶端知道應使用的驗證方式。
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = "Bearer";
        return WriteAsync(StatusCodes.Status401Unauthorized, "UNAUTHORIZED", "缺少或無效的 Bearer token。");
    }

    // 回 403，表示 token 有效但只有讀取權限。
    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) =>
        WriteAsync(StatusCodes.Status403Forbidden, "FORBIDDEN", "此 token 只有讀取權限。");

    // 使用與其他錯誤相同的格式，方便 AI 判斷。
    Task WriteAsync(int status, string code, string message)
    {
        Response.StatusCode = status;
        return Response.WriteAsJsonAsync(new ErrorBody(code, message));
    }
}
