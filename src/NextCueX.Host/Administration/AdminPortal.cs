using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.Extensions.FileProviders;

namespace NextCueX.Host;

/// <summary>
/// 後台專用的 HTTPS 入口。與待辦使用不同的連接埠，公開 Tunnel 只指向原本的埠，因此從外部無法到達，
/// 而不是只靠路徑隱藏。
/// </summary>
public sealed record AdminPortal(string Host, int Port, IReadOnlyList<IPNetwork> Sources, X509Certificate2 Certificate, X509Certificate2Collection Chain, string? Renewal)
{
    public const string Path = "/admin";
    const string Section = "NextCueX:Admin";

    /// <summary>可接受的內網範圍，含 VPN 常用的 100.64.0.0/10。來源清單必須落在其中，避免誤設成對外開放。</summary>
    static readonly IPNetwork[] PrivateRanges = [.. new[]
    {
        "127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16", "100.64.0.0/10", "::1/128", "fc00::/7", "fe80::/10",
    }.Select(range => IPNetwork.Parse(range))];

    /// <summary>代理或 Tunnel 會加上的標頭。後台不應經過它們，出現時代表入口設定錯誤，寧可拒絕。</summary>
    static readonly string[] ForwardingHeaders = ["Forwarded", "X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto", "CF-Connecting-IP", "CF-Ray"];

    // 讀取設定，全部留空代表關閉。只填一部分或範圍過寬時拒絕啟動，不以較寬鬆的方式執行。
    public static AdminPortal? Read(IConfiguration configuration, string keyDirectory, TimeProvider clock)
    {
        var section = configuration.GetSection(Section);
        if (!section.GetChildren().Any(setting => !string.IsNullOrWhiteSpace(setting.Value)))
            return null;

        var host = section["Host"]?.Trim() ?? "";
        if (Uri.CheckHostName(host) is not (UriHostNameType.Dns or UriHostNameType.IPv4))
            throw Invalid("Host", "須為瀏覽器開啟後台時使用的單一網域或 IPv4 位址，不含 https:// 與連接埠");
        if (!int.TryParse(section["Port"] ?? "5182", NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
            throw Invalid("Port", "須為 1 至 65535");
        var sources = (section["AllowedSources"] ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(ReadSource).ToArray();
        if (sources.Length == 0)
            throw Invalid("AllowedSources", "須列出允許的內網位址或網段，例如 192.168.1.0/24");
        // 框架會依此設定改寫來源位址，來源檢查就不再可信。
        if (configuration.GetValue<bool>("ForwardedHeaders_Enabled"))
            throw new InvalidOperationException("啟用後台時不可使用 ForwardedHeaders_Enabled，拒絕啟動。");

        // 兩項都留空才自動產生。只填一項視為自備憑證設定有誤，不改用自簽，否則填錯路徑也不會發現。
        string certificate, key;
        string? renewal = null;
        if (string.IsNullOrWhiteSpace(section["CertificateFile"]) && string.IsNullOrWhiteSpace(section["KeyFile"]))
        {
            (certificate, renewal) = AdminCertificate.Prepare(keyDirectory, host, clock);
            key = certificate;
        }
        else
            (certificate, key) = (ReadPem(section, "CertificateFile"), ReadPem(section, "KeyFile"));
        var chain = new X509Certificate2Collection();
        try
        {
            chain.ImportFromPem(certificate);
        }
        catch (CryptographicException)
        {
        }
        if (chain.Count == 0)
            throw Invalid("CertificateFile", "不是有效的 PEM 憑證");
        try
        {
            return new(host, port, sources, X509Certificate2.CreateFromPem(certificate, key), chain, renewal);
        }
        catch (Exception error) when (error is CryptographicException or ArgumentException)
        {
            throw Invalid("KeyFile", "不是有效的 PEM 私鑰，或與憑證不符"); // 不附上原因，以免帶出私鑰內容
        }
    }

    // 解析一個來源，單一位址視為只含自己的網段。
    static IPNetwork ReadSource(string text)
    {
        if (IPAddress.TryParse(text, out var address))
            text = $"{address}/{(address.GetAddressBytes().Length == 4 ? 32 : 128)}";
        return IPNetwork.TryParse(text, out var network)
            && PrivateRanges.Any(range => range.PrefixLength <= network.PrefixLength && range.Contains(network.BaseAddress))
            ? network
            : throw Invalid("AllowedSources", $"「{text}」不是有效的內網位址或網段");
    }

    // 讀取 PEM 檔案。
    static string ReadPem(IConfigurationSection section, string key)
    {
        try
        {
            return section[key] is { Length: > 0 } file ? File.ReadAllText(file) : throw Invalid(key, "為必填");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Invalid(key, "無法讀取檔案，請確認路徑與容器使用者（UID 1654）的讀取權限");
        }
    }

    // 建立指出設定名稱的啟動錯誤。
    static InvalidOperationException Invalid(string key, string reason) => new($"{Section}:{key} 設定有誤：{reason}。");

    // 在既有網址之外加上 HTTPS 監聽。若改用 Listen 會使 Urls 設定失效，原本的埠就不再提供服務。
    public void Listen(IWebHostBuilder host, IConfiguration configuration)
    {
        host.UseUrls($"{configuration["Urls"]};https://0.0.0.0:{Port}");
        host.ConfigureKestrel(kestrel => kestrel.ConfigureHttpsDefaults(https => (https.ServerCertificate, https.ServerCertificateChain) = (Certificate, Chain)));
    }

    // 列出指紋，自簽憑證無法由瀏覽器驗證，這是確認沒有連到其他主機的唯一方法。憑證是公開資訊，私鑰不可記錄。
    public void LogCertificate(ILogger logger)
    {
        if (Renewal is not null)
            logger.LogWarning("已自動產生後台憑證，原因：{Reason}。瀏覽器開啟時須確認一次", Renewal);
        logger.LogInformation("後台憑證的 SHA-256 指紋：{Fingerprint}，到期日：{Expires:yyyy-MM-dd}",
            Certificate.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant(), Certificate.NotAfter.ToUniversalTime());
    }

    // 判斷請求是否符合入口條件。以實際連線為準，不採信任何標頭宣稱的來源或協定。
    public bool Accepts(HttpContext context)
    {
        var source = context.Connection.RemoteIpAddress is { IsIPv4MappedToIPv6: true } mapped ? mapped.MapToIPv4() : context.Connection.RemoteIpAddress;
        return context.Features.Get<ITlsHandshakeFeature>() is not null
            && context.Request.Host.Host.Equals(Host, StringComparison.OrdinalIgnoreCase)
            && source is not null && Sources.Any(network => network.Contains(source))
            && !ForwardingHeaders.Any(context.Request.Headers.ContainsKey);
    }
}

public static class AdminPortalSetup
{
    // 依連接埠分流，須在其他中介軟體之前。後台埠只提供 /admin，其他埠一律沒有 /admin。
    public static void UseAdminPortal(this WebApplication app, AdminPortal? portal)
    {
        if (portal is not null)
        {
            var files = new PhysicalFileProvider(System.IO.Path.Combine(app.Environment.ContentRootPath, "adminroot"));
            app.MapWhen(context => context.Connection.LocalPort == portal.Port, admin =>
            {
                admin.Use((context, next) => CheckEntry(context, next, portal));
                admin.UseDefaultFiles(new DefaultFilesOptions { RequestPath = AdminPortal.Path, FileProvider = files });
                admin.UseStaticFiles(new StaticFileOptions
                {
                    RequestPath = AdminPortal.Path, FileProvider = files,
                    OnPrepareResponse = file => file.Context.Response.Headers.CacheControl = "no-cache",
                });
                admin.UseRouting();
                admin.UseAdminSession();
                admin.UseAuthorization();
                admin.UseEndpoints(_ => { }); // 路徑由 MapAdmin 註冊在整個應用程式
            });
        }
        app.Use((context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments(AdminPortal.Path))
                return next();
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        });
    }

    // 檢查入口條件並加上安全標頭。
    // 不送出 HSTS：它以網域為單位，會讓同一台主機以 HTTP 提供的手機頁無法開啟。
    static async Task CheckEntry(HttpContext context, RequestDelegate next, AdminPortal portal)
    {
        if (!portal.Accepts(context))
        {
            // 只記錄連線位址，供核對容器實際看到的來源。標頭可由對方任意填寫，因此不記錄。
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AdminPortal))
                .LogWarning("拒絕後台連線，來源 {Source}。請核對網域、允許的來源，以及是否經過代理", context.Connection.RemoteIpAddress);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new ErrorBody("SOURCE_NOT_ALLOWED", "此網域或來源不可使用後台。"));
            return;
        }
        if (!context.Request.Path.StartsWithSegments(AdminPortal.Path, out var rest))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        // 錯誤處理會清除標頭，因此在送出回應前才加上。
        context.Response.OnStarting(() =>
        {
            WebPage.AddSecurityHeaders(context.Response.Headers);
            if (rest.StartsWithSegments("/api"))
                context.Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });
        await next(context);
    }
}
