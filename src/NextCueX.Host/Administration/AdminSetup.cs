using System.Security.Cryptography;
using System.Text;
using NextCueX.Core;

namespace NextCueX.Host;

/// <summary>
/// 首次設定用的設定碼，證明操作者看得到服務日誌。只限制來源不夠，否則同一個內網的任何裝置都能搶先成為管理員。
/// 只存在記憶體，重新啟動即更換。
/// </summary>
public sealed class AdminSetup : IDisposable
{
    /// <summary>不含容易混淆的 0、1、I、L、O。</summary>
    const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    readonly SemaphoreSlim _gate = new(1, 1);
    string? _code;

    /// <summary>尚未建立管理員。</summary>
    public bool Required => _code is not null;

    // 產生設定碼，回傳分組後的寫法供日誌顯示。只在啟動時確認沒有管理員後呼叫。
    public string Begin()
    {
        _code = RandomNumberGenerator.GetString(Alphabet, 12);
        return $"{_code[..4]}-{_code[4..8]}-{_code[8..]}";
    }

    // 核對設定碼並建立管理員，成功後設定碼失效。逐一執行，同時送出時才不會都通過檢查；建立失敗時可用原本的設定碼重試。
    public async Task CompleteAsync(string? code, Func<Task> create)
    {
        await _gate.WaitAsync();
        try
        {
            if (_code is null)
                throw new TodoException(TodoErrorKind.Conflict, "SETUP_COMPLETED", "已經建立管理員，請重新整理後登入。");
            var entered = string.Concat((code ?? "").Where(char.IsLetterOrDigit)).ToUpperInvariant();
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(entered), Encoding.UTF8.GetBytes(_code)))
                throw new TodoException(TodoErrorKind.Validation, "SETUP_CODE_INVALID", "設定碼不正確，請使用最近一次啟動時日誌中的設定碼。");
            await create();
            _code = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
