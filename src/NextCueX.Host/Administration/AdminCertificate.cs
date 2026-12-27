using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using NextCueX.Infrastructure;

namespace NextCueX.Host;

/// <summary>
/// 沒有自備憑證時，後台使用的自簽憑證。與通知金鑰放在同一個目錄，但遺失或損毀時可以重新產生，
/// 代價只是瀏覽器須再確認一次，因此不像通知金鑰那樣拒絕啟動。
/// </summary>
public static class AdminCertificate
{
    const string FileName = "admin.pem";

    // 讀取可沿用的憑證，否則產生新的並附上原因。只在啟動時檢查，不為多年一次的更新增加背景排程。
    public static (string Pem, string? Renewal) Prepare(string directory, string host, TimeProvider clock)
    {
        var path = Path.Combine(directory, FileName);
        try
        {
            var pem = File.Exists(path) ? File.ReadAllText(path) : null;
            // 憑證只能記錄轉換後的網域，中文網域須先轉換才能比對，否則每次啟動都會重新產生。
            var renewal = pem is null ? "第一次使用" : FindRenewal(pem, new IdnMapping().GetAscii(host), clock);
            if (renewal is not null)
                Save(path, pem = Create(host, clock));
            return (pem!, renewal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"無法在 {directory} 讀寫後台憑證，請確認目錄存在且服務可以寫入，或自備憑證，拒絕啟動。");
        }
    }

    // 判斷更新的原因，可以沿用時為 null。
    static string? FindRenewal(string pem, string host, TimeProvider clock)
    {
        try
        {
            using var certificate = X509Certificate2.CreateFromPem(pem, pem);
            return !certificate.MatchesHostname(host) ? "網域或位址已變更"
                : certificate.NotAfter <= clock.GetUtcNow().AddDays(30) ? "即將到期" : null;
        }
        catch (Exception error) when (error is CryptographicException or ArgumentException)
        {
            return "檔案損毀";
        }
    }

    // 產生憑證與私鑰。不具 CA 用途，私鑰外洩時才不能用來冒充其他網站。
    static string Create(string host, TimeProvider clock)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=NextCueX", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(host, out var address))
            names.AddIpAddress(address);
        else
            names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false)); // 伺服器驗證
        // 往前一小時以容許裝置的時鐘誤差。Apple 裝置只接受 825 天以內的憑證。
        var start = clock.GetUtcNow().AddHours(-1);
        using var certificate = request.CreateSelfSigned(start, start.AddDays(825));
        return $"{certificate.ExportCertificatePem()}\n{key.ExportPkcs8PrivateKeyPem()}\n";
    }

    // 以只有服務可讀取的暫存檔寫完再改名，中途停止時不會留下只寫一半的憑證。
    static void Save(string path, string pem)
    {
        Database.CreatePrivateDirectory(Path.GetDirectoryName(path)!);
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var writer = new StreamWriter($"{path}.tmp", options))
            writer.Write(pem);
        File.Move($"{path}.tmp", path, overwrite: true);
    }
}
