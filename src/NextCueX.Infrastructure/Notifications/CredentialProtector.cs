using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using NextCueX.Core;

namespace NextCueX.Infrastructure;

/// <summary>
/// 以獨立目錄中的金鑰加密通知憑證，與後台 Cookie 的金鑰無關。
/// 每次都重新讀取目錄，還原金鑰後不必擔心快取，單人規模下成本可以忽略。
/// </summary>
public sealed class CredentialProtector(StoragePaths paths) : ICredentialProtector
{
    // 需要時建立金鑰。加密後立刻由磁碟讀回核對，目錄無法寫入時才不會留下重建後就解不開的密文。
    public string Protect(string field, string destination, string value)
    {
        try
        {
            Database.CreatePrivateDirectory(paths.Keys);
            var text = Open(field, destination, readOnly: false).Protect(value);
            Open(field, destination, readOnly: true).Unprotect(text);
            return text;
        }
        catch (Exception error) when (IsUnavailable(error))
        {
            throw new TodoException(TodoErrorKind.Conflict, "NOTIFY_KEY_UNAVAILABLE", "無法在金鑰目錄保存加密金鑰，設定未變更。請確認目錄存在且服務可以寫入。");
        }
    }

    // 只使用既有金鑰。過期的金鑰仍可解密，因此不可從目錄中刪除。
    public string Unprotect(string field, string destination, string value)
    {
        try
        {
            return Open(field, destination, readOnly: true).Unprotect(value);
        }
        catch (Exception error) when (IsUnavailable(error))
        {
            throw new TodoException(TodoErrorKind.Conflict, "NOTIFY_KEY_UNAVAILABLE", "無法解密通知憑證，金鑰遺失、不符，或資料已損毀。");
        }
    }

    // 開啟指定用途的加密器。唯讀時不自動產生金鑰，避免遺失後以新金鑰掩蓋問題。
    IDataProtector Open(string field, string destination, bool readOnly) =>
        DataProtectionProvider.Create(new DirectoryInfo(paths.Keys), builder =>
        {
            builder.SetApplicationName("NextCueX.Notifications");
            if (readOnly)
                builder.DisableAutomaticKeyGeneration();
        }).CreateProtector("NextCueX.Notifications", field, destination);

    // 金鑰缺少、不符或目錄無法存取時的例外。缺少金鑰時函式庫回報 InvalidOperationException。
    static bool IsUnavailable(Exception error) =>
        error is CryptographicException or IOException or UnauthorizedAccessException or InvalidOperationException;
}
