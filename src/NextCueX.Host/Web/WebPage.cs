namespace NextCueX.Host;

public static class WebPage
{
    // 頁面只使用自己的檔案。待辦標題可能來自外部內容，即使畫面處理有疏漏，也不執行夾帶的指令碼。
    const string ContentPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; font-src 'self'; img-src 'self'; connect-src 'self'; "
        + "form-action 'none'; base-uri 'none'; frame-ancestors 'none'";

    // 只在 AllowedOrigins 列出的網址提供手機頁，未設定時等於停用。公開網域不列入，因此經通道連入時看不到頁面。
    // 頁面本身不含待辦內容，可匿名讀取；資料一律以 token 向 API 取得。
    public static void UseWebPage(this WebApplication app)
    {
        var origins = SourceCheck.ReadList(app.Configuration, "NextCueX:AllowedOrigins");
        app.UseWhen(context => origins.Contains($"{context.Request.Scheme}://{context.Request.Host}"), page =>
        {
            page.UseDefaultFiles();
            page.UseStaticFiles(new StaticFileOptions
            {
                OnPrepareResponse = file =>
                {
                    // 每次向服務確認版本，升級後手機不會混用新舊檔案。
                    file.Context.Response.Headers.CacheControl = "no-cache";
                    AddSecurityHeaders(file.Context.Response.Headers);
                },
            });
        });
    }

    // 手機頁與後台共用的安全標頭。
    public static void AddSecurityHeaders(IHeaderDictionary headers)
    {
        headers.ContentSecurityPolicy = ContentPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
    }
}
