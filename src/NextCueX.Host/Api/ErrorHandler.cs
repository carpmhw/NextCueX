using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using NextCueX.Core;

namespace NextCueX.Host;

public sealed record ErrorBody(string Code, string Message);

/// <summary>將例外轉成統一的錯誤格式。未預期的錯誤只記錄在伺服器，不回傳細節。</summary>
public sealed class ErrorHandler(ILogger<ErrorHandler> logger) : IExceptionHandler
{
    // 框架產生的參數錯誤訊息可能含有使用者輸入，因此改用固定文字。
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        if (exception is BadHttpRequestException { InnerException: JsonException json })
            exception = TodoJson.ToTodoException(json);
        var (status, body) = exception switch
        {
            TodoException e => (e.Kind switch
            {
                TodoErrorKind.NotFound => StatusCodes.Status404NotFound,
                TodoErrorKind.Conflict => StatusCodes.Status409Conflict,
                _ => StatusCodes.Status400BadRequest,
            }, new ErrorBody(e.Code, e.Message)),
            BadHttpRequestException e => (e.StatusCode, new ErrorBody("VALIDATION_FAILED", "請求內容或參數無效。")),
            _ => (StatusCodes.Status500InternalServerError, new ErrorBody("INTERNAL_ERROR", "伺服器發生錯誤，資料未變更。")),
        };
        if (status == StatusCodes.Status500InternalServerError)
            logger.LogError(exception, "處理請求時發生未預期的錯誤");
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(body, ct);
        return true;
    }
}
