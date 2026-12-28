using System.Net;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace NextCueX.Tests;

/// <summary>以瀏覽器操作後台，並由 API 或資料庫核對實際結果。</summary>
public sealed class AdminPageTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    static readonly string[] Scripts = ["/admin/theme.js", "/admin/app.js", "/admin/js/api.js", "/admin/js/ui.js", "/admin/js/clients.js",
        "/admin/js/notifications.js", "/admin/js/pages.js"];

    readonly TestApp _app = TestApp.ForAdmin();
    readonly List<string> _errors = [];

    public void Dispose() => _app.Dispose();

    /// <summary>開啟後台，時鐘與服務一致。</summary>
    async Task<IPage> Open(int width = 1280, string? script = null, string path = "/admin/", TestApp? app = null)
    {
        var context = await chromium.Browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = width, Height = 844 }, IgnoreHTTPSErrors = true, Locale = "zh-TW", TimezoneId = "Asia/Taipei",
        });
        context.SetDefaultTimeout(5000);
        await context.GrantPermissionsAsync(["clipboard-read", "clipboard-write"]);
        if (script is not null)
            await context.AddInitScriptAsync(script);
        var page = await context.NewPageAsync();
        page.PageError += (_, error) => _errors.Add(error);
        page.Console += (_, message) => { if (message.Type == "error" && !message.Text.StartsWith("Failed to load resource")) _errors.Add(message.Text); };
        await page.Clock.SetFixedTimeAsync(_app.Clock.Now.UtcDateTime);
        await page.GotoAsync((app ?? _app).AdminUrl + path);
        return page;
    }

    /// <summary>輸入密碼並送出。</summary>
    static async Task SubmitLogin(IPage page, string password = TestApp.AdminPassword)
    {
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync(password);
        await Button(page, "登入").ClickAsync();
    }

    /// <summary>登入，等到清單出現。</summary>
    async Task<IPage> Login(int width = 1280, string? script = null)
    {
        var page = await Open(width, script);
        await SubmitLogin(page);
        await Expect(Row(page, "chatgpt")).ToBeVisibleAsync();
        return page;
    }

    // 以畫面上的名稱尋找元素，與使用者辨識的方式一致。
    static ILocator Button(IPage page, string name) => page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
    static ILocator Link(IPage page, string name) => page.GetByRole(AriaRole.Link, new() { Name = name, Exact = true });
    static ILocator Row(IPage page, string name) => page.Locator(".row", new() { Has = page.Locator("b", new() { HasTextRegex = new($"^{name}$") }) });
    static ILocator Dialog(IPage page) => page.GetByRole(AriaRole.Dialog);
    static ILocator InDialog(IPage page, string name) => Dialog(page).GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
    static ILocator Status(IPage page) => page.GetByRole(AriaRole.Status);
    static ILocator Side(IPage page) => page.GetByRole(AriaRole.Complementary);

    /// <summary>確認內容沒有超出畫面寬度。</summary>
    static async Task FitsWidth(IPage page) =>
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"), $"{page.Url} 出現橫向捲動");

    /// <summary>讀取 Client 能否以 token 存取待辦。</summary>
    async Task<HttpStatusCode> Access(string token) => (await _app.WithToken(token).GetAsync("/api/tasks")).StatusCode;

    [Theory]
    [InlineData(320)]
    [InlineData(390)]
    [InlineData(1280)]
    public async Task 登入後進入清單_各頁都不需橫向捲動且沒有錯誤(int width)
    {
        await _app.Manage(c => c.CreateAsync(new("r1", new string('長', 60) + new string('W', 40), NextCueX.Core.ClientAuth.Bearer), default));
        var loaded = new List<string>();
        var page = await Open(width);
        page.Response += (_, response) => { if (response.Request.ResourceType == "script") loaded.Add(new Uri(response.Url).AbsolutePath); };
        await FitsWidth(page);
        await Expect(page.GetByRole(AriaRole.Navigation)).ToBeHiddenAsync();
        await SubmitLogin(page, "wrong-password");
        await Expect(page.GetByRole(AriaRole.Alert)).ToContainTextAsync("密碼不正確");
        await Expect(page.GetByLabel("密碼", new() { Exact = true })).ToBeFocusedAsync();
        await SubmitLogin(page);
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Client 管理" })).ToBeVisibleAsync();
        await FitsWidth(page);
        foreach (var name in new[] { "總覽", "通知設定", "操作紀錄", "帳號設定" })
        {
            await Link(page, name).ClickAsync();
            await Expect(page.GetByRole(AriaRole.Heading, new() { Name = name, Level = 1 })).ToBeVisibleAsync();
            await Expect(Link(page, name)).ToHaveAttributeAsync("aria-current", "page");
            await FitsWidth(page);
        }
        await page.ReloadAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "帳號設定", Level = 1 })).ToBeVisibleAsync();
        Assert.Equal(Scripts.Order(), loaded.Order());
        await Button(page, "登出").ClickAsync();
        await Expect(page.GetByLabel("密碼", new() { Exact = true })).ToBeVisibleAsync();
        await page.ReloadAsync();
        await Expect(page.GetByLabel("密碼", new() { Exact = true })).ToBeVisibleAsync();
        Assert.Empty(_errors);
    }

    [Theory]
    [InlineData(320)]
    [InlineData(1280)]
    public async Task 沒有管理員時以設定碼建立_完成後進入清單(int width)
    {
        using var app = TestApp.ForSetup(fresh: true);
        var page = await Open(width, app: app);
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "建立管理員" })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Navigation)).ToBeHiddenAsync();
        await FitsWidth(page);
        var (code, next, repeat) = (page.GetByLabel("設定碼"), page.GetByLabel("密碼（至少 8 字元）"), page.GetByLabel("再次輸入密碼"));
        await Expect(page.GetByLabel("帳號")).ToHaveValueAsync("admin");
        await Expect(next).ToHaveAttributeAsync("autocomplete", "new-password");

        // 只用鍵盤操作
        await code.PressSequentiallyAsync("AAAA-AAAA-AAAA");
        await next.PressSequentiallyAsync(TestApp.AdminPassword);
        await repeat.PressSequentiallyAsync("different");
        await repeat.PressAsync("Enter");
        await Expect(page.GetByText("兩次輸入的密碼不同")).ToBeVisibleAsync();
        await repeat.FillAsync(TestApp.AdminPassword);
        await repeat.PressAsync("Enter");
        await Expect(page.GetByRole(AriaRole.Alert)).ToContainTextAsync("設定碼不正確");
        await Expect(code).ToBeFocusedAsync();
        await code.FillAsync(app.SetupCode!);
        await code.PressAsync("Enter");
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Client 管理" })).ToBeVisibleAsync();
        await FitsWidth(page);

        await Button(page, "登出").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "管理員登入" })).ToBeVisibleAsync();
        await SubmitLogin(page);
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Client 管理" })).ToBeVisibleAsync();
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 設定途中服務重新啟動時提示使用新的設定碼()
    {
        using var app = TestApp.ForSetup();
        var page = await Open(app: app);
        await page.GetByLabel("設定碼").FillAsync(app.SetupCode!);
        await page.GetByLabel("密碼（至少 8 字元）").FillAsync(TestApp.AdminPassword);
        await page.GetByLabel("再次輸入密碼").FillAsync(TestApp.AdminPassword);
        app.Restart();
        await Button(page, "建立並登入").ClickAsync();
        await Expect(Status(page)).ToContainTextAsync("新的設定碼");
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "建立管理員" })).ToBeVisibleAsync();
    }

    /// <summary>目前實際呈現的背景是否為深色。</summary>
    static Task<bool> IsDark(IPage page) => page.EvaluateAsync<bool>("getComputedStyle(document.body).backgroundColor === 'rgb(14, 23, 20)'");

    [Fact]
    public async Task 外觀預設跟隨系統_手選後保留並可恢復()
    {
        var page = await Login(390);
        var theme = page.GetByLabel("外觀模式");
        foreach (var dark in new[] { true, false })
        {
            await page.EmulateMediaAsync(new() { ColorScheme = dark ? ColorScheme.Dark : ColorScheme.Light });
            Assert.Equal(dark, await IsDark(page));
            await Expect(page.Locator("meta[name=theme-color]")).ToHaveAttributeAsync("content", dark ? "#0e1714" : "#f5f7f6");
        }
        await theme.SelectOptionAsync("深色");
        Assert.True(await IsDark(page));
        await page.ReloadAsync();
        await Expect(theme).ToHaveValueAsync("dark");
        Assert.True(await IsDark(page));

        await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await theme.SelectOptionAsync("淺色");
        Assert.False(await IsDark(page));
        await theme.SelectOptionAsync("跟隨系統");
        Assert.True(await IsDark(page));
        Assert.Null(await page.EvaluateAsync<string?>("localStorage.getItem('nextcuex-admin-theme')"));
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 瀏覽器禁止儲存時仍可當頁切換外觀()
    {
        var page = await Login(script: "Object.defineProperty(window, 'localStorage', { get() { throw new DOMException('denied', 'SecurityError'); } });");
        await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Light });
        await page.GetByLabel("外觀模式").SelectOptionAsync("深色");
        Assert.True(await IsDark(page));
        await Expect(Status(page)).ToContainTextAsync("僅在本頁生效");
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 只用鍵盤即可瀏覽_確認視窗預設停在取消且關閉後焦點返回()
    {
        var page = await Login();
        await page.ReloadAsync();
        await Expect(Row(page, "chatgpt")).ToBeVisibleAsync();
        await page.Keyboard.PressAsync("Tab");
        await Expect(Link(page, "跳到主要內容")).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Enter");
        await Expect(page.Locator("main")).ToBeFocusedAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Client 管理" })).ToBeVisibleAsync();

        await Row(page, "claude").FocusAsync();
        Assert.NotEqual("none", await page.EvaluateAsync<string>("getComputedStyle(document.activeElement).outlineStyle"));
        await page.Keyboard.PressAsync("Enter");
        await Expect(Side(page)).ToContainTextAsync("claude");
        await Side(page).GetByRole(AriaRole.Button, new() { Name = "停用" }).FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        await Expect(InDialog(page, "取消")).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Escape");
        await Expect(Dialog(page)).ToBeHiddenAsync();
        await Expect(Side(page).GetByRole(AriaRole.Button, new() { Name = "停用" })).ToBeFocusedAsync();
        Assert.True((await _app.Client("claude")).Enabled);
    }

    [Fact]
    public async Task 修改密碼後須以新密碼重新登入()
    {
        var page = await Login();
        await Link(page, "帳號設定").ClickAsync();
        var (current, next, repeat) = (page.GetByLabel("目前密碼"), page.GetByLabel("新密碼（至少 8 字元）"), page.GetByLabel("再次輸入新密碼"));
        await current.FillAsync("wrong-password");
        await next.FillAsync("更換後的密碼-staple");
        await repeat.FillAsync("不一樣的內容");
        await Button(page, "更新密碼").ClickAsync();
        await Expect(repeat).ToBeFocusedAsync();
        await repeat.FillAsync("更換後的密碼-staple");
        await Button(page, "更新密碼").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Alert)).ToContainTextAsync("目前密碼不正確");
        await Expect(current).ToBeFocusedAsync();
        await current.FillAsync(TestApp.AdminPassword);
        await Button(page, "更新密碼").ClickAsync();
        await Expect(Status(page)).ToContainTextAsync("密碼已更新");
        await SubmitLogin(page);
        await Expect(page.GetByRole(AriaRole.Alert)).ToContainTextAsync("密碼不正確");
        await SubmitLogin(page, "更換後的密碼-staple");
        await Expect(page.GetByRole(AriaRole.Navigation)).ToBeVisibleAsync();
    }

    [Fact]
    public async Task 搜尋與篩選名稱_沒有符合時提示_異動後保留條件()
    {
        var page = await Login();
        await page.GetByLabel("搜尋 Client 名稱").FillAsync("CLA");
        await Expect(page.Locator("button.row")).ToHaveCountAsync(1);
        await Expect(Side(page)).ToContainTextAsync("claude");
        await Side(page).GetByRole(AriaRole.Button, new() { Name = "停用" }).ClickAsync();
        await InDialog(page, "停用").ClickAsync();
        await Expect(Status(page)).ToContainTextAsync("已停用「claude」");
        await Expect(page.GetByLabel("搜尋 Client 名稱")).ToHaveValueAsync("CLA");
        await page.GetByLabel("篩選狀態").SelectOptionAsync("啟用中");
        await Expect(page.GetByText("找不到符合條件的 Client")).ToBeVisibleAsync();
        await Expect(Side(page)).ToBeHiddenAsync();
        await page.GetByLabel("搜尋 Client 名稱").FillAsync("");
        await Expect(page.Locator("button.row")).ToHaveCountAsync(3);
        await page.GetByLabel("篩選狀態").SelectOptionAsync("已停用");
        await Expect(page.Locator("button.row")).ToHaveCountAsync(1);
        Assert.Equal(HttpStatusCode.Unauthorized, await Access(TestApp.Claude.Token));
    }

    [Fact]
    public async Task 名單為空時引導新增_Token_只顯示一次且可複製()
    {
        foreach (var name in new[] { "chatgpt", "claude", "viewer", "phone" })
            await _app.Remove(name);
        var page = await Open();
        await SubmitLogin(page);
        await Expect(page.GetByText("尚無 Client")).ToBeVisibleAsync();
        await Button(page, "新增 Client").ClickAsync();
        await Expect(Dialog(page).GetByLabel("存取權限")).ToHaveValueAsync("ReadOnly");
        await Dialog(page).GetByLabel("Client 名稱").FillAsync("每日摘要");
        await InDialog(page, "建立 Client").ClickAsync();
        var field = Dialog(page).GetByLabel("Token", new() { Exact = true });
        var token = await field.InputValueAsync();
        Assert.Equal(HttpStatusCode.OK, await Access(token));
        await InDialog(page, "複製").ClickAsync();
        await Expect(Dialog(page)).ToContainTextAsync("已複製");
        Assert.Equal(token, await page.EvaluateAsync<string>("navigator.clipboard.readText()"));
        await page.Keyboard.PressAsync("Escape"); // 誤按不可關閉，否則就看不到了
        await Expect(field).ToBeVisibleAsync();
        await InDialog(page, "我已保存").ClickAsync();
        await Expect(Row(page, "每日摘要")).ToContainTextAsync("唯讀");
        Assert.DoesNotContain(token, await page.ContentAsync());
        await page.ReloadAsync();
        await Expect(Row(page, "每日摘要")).ToBeVisibleAsync();
        Assert.DoesNotContain(token, await page.ContentAsync());
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 取消重設保留舊_Token_確認後舊值立即失效()
    {
        var page = await Login();
        await Side(page).GetByRole(AriaRole.Button, new() { Name = "重設 Token" }).ClickAsync();
        await InDialog(page, "取消").ClickAsync();
        Assert.Equal(HttpStatusCode.OK, await Access(TestApp.ChatGpt.Token));
        await Side(page).GetByRole(AriaRole.Button, new() { Name = "重設 Token" }).ClickAsync();
        await InDialog(page, "重設 Token").ClickAsync();
        var token = await Dialog(page).GetByLabel("Token", new() { Exact = true }).InputValueAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, await Access(TestApp.ChatGpt.Token));
        Assert.Equal(HttpStatusCode.OK, await Access(token));
    }

    [Fact]
    public async Task 重設的回應遺失時_重試不會誤稱有新_Token_並說明如何處理()
    {
        var page = await Login();
        var lost = true;
        await page.RouteAsync("**/token", async route =>
        {
            if (!lost)
            {
                await route.ContinueAsync();
                return;
            }
            lost = false;
            await route.FetchAsync(new() { Url = route.Request.Url.Replace(TestApp.PageHost, "127.0.0.1"), Headers = Merge(await route.Request.AllHeadersAsync(), new Uri(_app.AdminUrl).Authority) });
            await route.AbortAsync();
        });
        await Side(page).GetByRole(AriaRole.Button, new() { Name = "重設 Token" }).ClickAsync();
        await InDialog(page, "重設 Token").ClickAsync();
        await Expect(Dialog(page).GetByRole(AriaRole.Alert)).ToContainTextAsync("連不到服務");
        await InDialog(page, "重設 Token").ClickAsync();
        await Expect(Dialog(page)).ToContainTextAsync("再重設一次");
        Assert.Equal(1, _app.Sql<int>("SELECT COUNT(*) FROM AuditEntries WHERE Action='ResetToken'"));
    }

    /// <summary>改連本機位址時保留原本的網域，否則入口會拒絕。</summary>
    static Dictionary<string, string> Merge(Dictionary<string, string> headers, string host) =>
        headers.Where(h => !h.Key.StartsWith(':')).Append(new("host", host)).ToDictionary();

    [Fact]
    public async Task 登入_Client_的欄位隨驗證方式切換_錯誤指出欄位_編輯不可改驗證方式()
    {
        _app.Settings = [.. _app.Settings, ("NextCueX:CloudflareTeam", FakeCloudflare.Team)];
        _app.Restart();
        var page = await Login();
        await Button(page, "新增 Client").ClickAsync();
        var (name, audience, email) = (Dialog(page).GetByLabel("Client 名稱"), Dialog(page).GetByLabel("Application AUD"), Dialog(page).GetByLabel("允許的信箱"));
        await Expect(audience).ToBeHiddenAsync();
        await Dialog(page).GetByLabel("驗證方式").SelectOptionAsync("Cloudflare Access");
        await name.FillAsync("CLAUDE");
        await audience.FillAsync(FakeCloudflare.Audience);
        await email.FillAsync(FakeCloudflare.Email);
        await InDialog(page, "建立 Client").ClickAsync();
        await Expect(name).ToBeFocusedAsync();
        await Expect(name).ToHaveAttributeAsync("aria-invalid", "true");
        await Expect(name).ToHaveAccessibleDescriptionAsync("已有其他 Client 使用這個名稱（不分大小寫）。");
        await name.FillAsync("ChatGPT 遠端");
        await InDialog(page, "建立 Client").ClickAsync();
        await Expect(Dialog(page)).ToBeHiddenAsync();
        await Expect(Side(page)).ToContainTextAsync(FakeCloudflare.Audience);
        await Expect(Side(page).GetByRole(AriaRole.Button, new() { Name = "重設 Token" })).ToHaveCountAsync(0);
        Assert.Equal(HttpStatusCode.OK, (await _app.ViaCloudflare(_app.Cloudflare.Sign()).GetAsync("/api/tasks")).StatusCode);

        await Side(page).GetByRole(AriaRole.Button, new() { Name = "編輯" }).ClickAsync();
        await Expect(Dialog(page).GetByLabel("驗證方式")).ToBeDisabledAsync();
        await audience.FillAsync("aud-new");
        await Dialog(page).GetByLabel("存取權限").SelectOptionAsync("讀寫");
        await InDialog(page, "儲存變更").ClickAsync();
        await Expect(Status(page)).ToContainTextAsync("已更新「ChatGPT 遠端」");
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.ViaCloudflare(_app.Cloudflare.Sign()).GetAsync("/api/tasks")).StatusCode);
        await _app.Create("新配對可寫", http: _app.ViaCloudflare(_app.Cloudflare.Sign("aud-new")));
    }

    [Fact]
    public async Task 未設定團隊時不可選擇登入方式()
    {
        var page = await Login();
        await Button(page, "新增 Client").ClickAsync();
        await Expect(Dialog(page).Locator("option", new() { HasText = "Cloudflare Access" })).ToBeDisabledAsync();
        await Expect(Dialog(page)).ToContainTextAsync("CloudflareTeam");
    }

    [Fact]
    public async Task 版本衝突時載入最新內容_不會覆蓋()
    {
        var page = await Login();
        await Side(page).GetByRole(AriaRole.Button, new() { Name = "編輯" }).ClickAsync();
        var client = await _app.Client("chatgpt");
        await _app.Manage(c => c.UpdateAsync(client.Id, new("r1", client.Version, "已由別處改名"), default));
        await Dialog(page).GetByLabel("Client 名稱").FillAsync("我的名稱");
        await InDialog(page, "儲存變更").ClickAsync();
        await Expect(Dialog(page).GetByRole(AriaRole.Alert)).ToContainTextAsync("已載入最新內容");
        await Expect(Dialog(page).GetByLabel("Client 名稱")).ToHaveValueAsync("已由別處改名");
        await InDialog(page, "取消").ClickAsync();

        client = await _app.Client("已由別處改名");
        await _app.Manage(c => c.SetEnabledAsync(client.Id, new("r2", client.Version, false), default));
        await Side(page).GetByRole(AriaRole.Button, new() { Name = "刪除" }).ClickAsync();
        await InDialog(page, "刪除").ClickAsync();
        await Expect(Status(page)).ToContainTextAsync("已載入最新內容");
        await Expect(Row(page, "已由別處改名")).ToContainTextAsync("已停用");
    }

    [Fact]
    public async Task 工作階段過期後的操作回到登入_重新登入可繼續()
    {
        var page = await Login();
        _app.Clock.Now = _app.Clock.Now.AddMinutes(31);
        await Side(page).GetByRole(AriaRole.Button, new() { Name = "停用" }).ClickAsync();
        await InDialog(page, "停用").ClickAsync();
        await Expect(Status(page)).ToContainTextAsync("登入已失效");
        await Expect(Dialog(page)).ToBeHiddenAsync();
        await Expect(page.GetByRole(AriaRole.Navigation)).ToBeHiddenAsync();
        Assert.DoesNotContain("viewer", await page.ContentAsync());
        Assert.True((await _app.Client("chatgpt")).Enabled);
        await SubmitLogin(page);
        await Expect(Row(page, "chatgpt")).ToContainTextAsync("啟用中");
    }

    [Fact]
    public async Task 服務重新啟動後的操作也會回到登入()
    {
        var page = await Login();
        _app.Restart();
        await Side(page).GetByRole(AriaRole.Button, new() { Name = "停用" }).ClickAsync();
        await InDialog(page, "停用").ClickAsync();
        await Expect(Status(page)).ToContainTextAsync("登入已失效");
        await SubmitLogin(page);
        await Expect(Row(page, "chatgpt")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task 手機以對話框呈現詳情_可停用與刪除()
    {
        var page = await Login(390);
        await Expect(Side(page)).ToBeHiddenAsync();
        await Row(page, "claude").ClickAsync();
        await Expect(Dialog(page)).ToContainTextAsync("Bearer Token");
        await InDialog(page, "關閉").ClickAsync();
        await Row(page, "claude").ClickAsync();
        await InDialog(page, "停用").ClickAsync();
        await InDialog(page, "取消").ClickAsync();
        Assert.True((await _app.Client("claude")).Enabled);
        await Row(page, "claude").ClickAsync();
        await InDialog(page, "刪除").ClickAsync();
        await InDialog(page, "刪除").ClickAsync();
        await Expect(Status(page)).ToContainTextAsync("已刪除「claude」");
        await Expect(Row(page, "claude")).ToHaveCountAsync(0);
        Assert.Equal(HttpStatusCode.Unauthorized, await Access(TestApp.Claude.Token));
    }

    [Fact]
    public async Task 總覽統計與最近存取隨異動更新_紀錄列出對象與結果()
    {
        await _app.Get("/api/tasks");
        _app.Clock.Now = _app.Clock.Now.AddMinutes(2);
        var page = await Login();
        await Link(page, "總覽").ClickAsync();
        var totals = page.Locator(".totals");
        await Expect(totals).ToHaveTextAsync("全部 Client4啟用中4已停用0可寫入3");
        await Expect(page.Locator("main")).ToContainTextAsync("最近存取：chatgpt，2 分鐘前");

        await Link(page, "Client 管理").ClickAsync();
        await Expect(Row(page, "claude")).ToContainTextAsync("尚未存取");
        await Side(page).GetByRole(AriaRole.Button, new() { Name = "停用" }).ClickAsync();
        await InDialog(page, "停用").ClickAsync();
        await Expect(Row(page, "chatgpt")).ToContainTextAsync("已停用");
        await Access(TestApp.ChatGpt.Token);
        await Link(page, "總覽").ClickAsync();
        await Expect(totals).ToHaveTextAsync("全部 Client4啟用中3已停用1可寫入2");
        await Expect(page.Locator(".entry").First).ToContainTextAsync("停用「chatgpt」");

        await new AdminSession(_app).Login("wrong-password", HttpStatusCode.BadRequest);
        await Link(page, "操作紀錄").ClickAsync();
        await Expect(page.Locator(".entry").First).ToContainTextAsync("登入");
        await Expect(page.Locator(".entry").First).ToContainTextAsync("失敗：密碼不正確");
        await Expect(page.Locator(".entry").First).ToContainTextAsync("12/22 09:02");
        await Expect(page.Locator(".entry").Nth(1)).ToContainTextAsync("成功");
    }

    [Fact]
    public async Task 紀錄超過一頁時可載入更早的內容()
    {
        for (var i = 0; i < 60; i++)
            await _app.Manage(async c => { await c.RecordAsync(NextCueX.Core.AuditAction.Logout, "admin", "OK"); return 0; });
        var page = await Login();
        await Link(page, "操作紀錄").ClickAsync();
        await Expect(page.Locator(".entry")).ToHaveCountAsync(50);
        await Button(page, "載入更早的紀錄").ClickAsync();
        await Expect(page.Locator(".entry")).ToHaveCountAsync(63);
        await Expect(Button(page, "載入更早的紀錄")).ToBeHiddenAsync();
        await Expect(page.Locator(".entry").Last).ToContainTextAsync("匯入");
    }

    [Fact]
    public async Task 名稱一律以純文字呈現_不執行夾帶的內容()
    {
        const string Name = "<img src=x onerror=\"document.title='壞了'\"><b>粗體</b>";
        await _app.Manage(c => c.CreateAsync(new("r1", Name, NextCueX.Core.ClientAuth.Bearer), default));
        var page = await Login();
        await page.GetByLabel("搜尋 Client 名稱").FillAsync("onerror");
        await Expect(page.Locator("button.row b")).ToHaveTextAsync(Name);
        await Expect(Side(page).GetByRole(AriaRole.Heading, new() { Name = Name })).ToBeVisibleAsync();
        await Link(page, "操作紀錄").ClickAsync();
        await Expect(page.Locator(".entry", new() { HasText = Name })).ToHaveCountAsync(1);
        Assert.Equal(0, await page.Locator("main img").CountAsync());
        Assert.Equal("NextCueX 管理後台", await page.TitleAsync());
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 重設後清單更新失敗_仍顯示新_Token_按上一頁也不會消失()
    {
        var page = await Login();
        await Link(page, "總覽").ClickAsync();
        await Expect(page.Locator(".totals")).ToBeVisibleAsync();
        await Link(page, "Client 管理").ClickAsync();
        await Expect(Side(page)).ToBeVisibleAsync();
        await page.RouteAsync("**/admin/api/clients", route => route.AbortAsync());
        await Side(page).GetByRole(AriaRole.Button, new() { Name = "重設 Token" }).ClickAsync();
        await InDialog(page, "重設 Token").ClickAsync();
        var field = Dialog(page).GetByLabel("Token", new() { Exact = true });
        Assert.Equal(HttpStatusCode.OK, await Access(await field.InputValueAsync()));
        await Expect(page.Locator("#status")).ToContainTextAsync("清單");
        await page.UnrouteAsync("**/admin/api/clients");
        await page.GoBackAsync();
        await Expect(page.Locator(".totals")).ToBeVisibleAsync();
        await Expect(field).ToBeVisibleAsync();
        await InDialog(page, "我已保存").ClickAsync();
        await Expect(Dialog(page)).ToBeHiddenAsync();
    }

    [Fact]
    public async Task 較晚回應的頁面不會蓋掉目前頁面()
    {
        var page = await Login();
        var release = new TaskCompletionSource();
        await page.RouteAsync("**/audit?*", async route => { await release.Task; await route.ContinueAsync(); });
        await Link(page, "操作紀錄").ClickAsync();
        await Link(page, "帳號設定").ClickAsync();
        await Expect(page.GetByLabel("目前密碼")).ToBeVisibleAsync();
        await page.RunAndWaitForResponseAsync(() => { release.SetResult(); return Task.CompletedTask; }, "**/audit?*");
        await page.EvaluateAsync("new Promise(done => setTimeout(done, 100))");
        await Expect(page.GetByLabel("目前密碼")).ToBeVisibleAsync();
        await Expect(Link(page, "帳號設定")).ToHaveAttributeAsync("aria-current", "page");
    }

    static ILocator Field(IPage page, string name) => page.GetByRole(AriaRole.Textbox, new() { Name = name });
    static ILocator Result(IPage page) => page.Locator(".result");

    /// <summary>登入並開啟通知設定。</summary>
    async Task<IPage> OpenNotifications(int width = 1280)
    {
        var page = await Login(width);
        await Link(page, "通知設定").ClickAsync();
        await Expect(Field(page, "ntfy 伺服器網址")).ToBeVisibleAsync();
        return page;
    }

    [Theory]
    [InlineData(390)]
    [InlineData(1280)]
    public async Task 首次設定_測試後啟用_憑證不會回填(int width)
    {
        var page = await OpenNotifications(width);
        await Button(page, "測試連線").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Alert).Last).ToContainTextAsync("請先填寫並儲存");
        await Field(page, "ntfy 伺服器網址").FillAsync("http://ntfy");
        await Field(page, "Topic").FillAsync("todo");
        await Field(page, "ntfy Token").FillAsync(FakeNtfy.Token);
        await Expect(page.Locator("form")).ToContainTextAsync("明文傳送 Token");
        await Button(page, "測試連線").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Alert).Last).ToContainTextAsync("尚未儲存");
        Assert.Empty(_app.Ntfy.Requests);

        await Button(page, "儲存設定").ClickAsync();
        await Expect(Status(page).First).ToContainTextAsync("通知目前已停用");
        await Expect(Button(page, "儲存設定")).ToBeFocusedAsync();
        await Expect(Field(page, "ntfy Token")).ToHaveValueAsync("");
        await Expect(page.Locator("form")).ToContainTextAsync("已設定，留空則保留");
        await Button(page, "測試連線").ClickAsync();
        await Expect(Result(page)).ToContainTextAsync("帳號驗證成功");
        Assert.Empty(_app.Ntfy.Received);

        await Button(page, "傳送測試通知").ClickAsync();
        await Expect(Dialog(page)).ToContainTextAsync("http://ntfy");
        await Expect(Dialog(page)).ToContainTextAsync("「todo」");
        await InDialog(page, "取消").ClickAsync();
        Assert.Empty(_app.Ntfy.Received);
        await Button(page, "傳送測試通知").ClickAsync();
        await InDialog(page, "傳送測試通知").ClickAsync();
        await Expect(Result(page)).ToContainTextAsync("不代表手機已收到");
        Assert.Single(_app.Ntfy.Received);

        await page.GetByLabel("啟用通知").CheckAsync();
        await Button(page, "儲存設定").ClickAsync();
        await Expect(Status(page).First).ToContainTextAsync("通知目前啟用中");
        Assert.Equal("1|2", _app.Sql<string>("SELECT Enabled || '|' || Version FROM NotificationSettings"));
        await FitsWidth(page);
        Assert.DoesNotContain(FakeNtfy.Token, await page.ContentAsync()
            + await page.EvaluateAsync<string>("JSON.stringify([{...localStorage}, {...sessionStorage}, [...document.querySelectorAll('input')].map(i => i.value)])"));

        await Link(page, "操作紀錄").ClickAsync();
        await Expect(page.Locator(".entry").Nth(0)).ToContainTextAsync("編輯「通知設定」版本 2；啟用通知");
        await Expect(page.Locator(".entry").Nth(1)).ToContainTextAsync("傳送測試通知「通知設定」版本 1");
        await Expect(page.Locator(".entry").Nth(2)).ToContainTextAsync("測試連線「通知設定」版本 1");
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 啟用_Access_須填兩個憑證_換伺服器須重填_停用時提示清除()
    {
        await _app.Configure(true, "https://ntfy.example.com", "todo", FakeNtfy.Token);
        _app.Ntfy.Accepted.Add($"https://ntfy.example.com|Bearer {FakeNtfy.Token}");
        var page = await OpenNotifications();
        var access = page.GetByLabel("經由 Cloudflare Access 連線");
        var (id, secret) = (Field(page, "Client ID"), Field(page, "Client Secret"));
        await Expect(id).ToBeHiddenAsync();
        await access.CheckAsync();
        await id.FillAsync("CF-Access-Client-Id: abc");
        await access.UncheckAsync(); // 隱藏欄位的內容不會送出，因此不算未儲存的變更
        await Button(page, "測試連線").ClickAsync();
        await Expect(Result(page)).ToContainTextAsync("成功");
        _app.Ntfy.Requests.Clear();
        await access.CheckAsync();
        await secret.FillAsync("secret-1");
        await Button(page, "儲存設定").ClickAsync();
        await Expect(id).ToBeFocusedAsync();
        await Expect(id).ToHaveAccessibleDescriptionAsync("請填寫 Client ID。內容不可含空白，也不要連同標頭名稱一起貼上。");
        await id.FillAsync("abc.access");
        await Button(page, "儲存設定").ClickAsync();
        await Expect(Status(page).First).ToContainTextAsync("已儲存");
        await Button(page, "測試連線").ClickAsync();
        await Expect(Result(page)).ToContainTextAsync("成功");
        Assert.Equal(["GET https://ntfy.example.com/v1/account|abc.access|secret-1"], _app.Ntfy.Requests);

        await id.FillAsync("new.access"); // 換 Client ID 時，Secret 改為必填
        await Expect(secret).ToHaveAttributeAsync("required", "");
        await id.FillAsync("");
        await Field(page, "ntfy 伺服器網址").FillAsync("https://other.example.com");
        await Expect(page.Locator("form")).ToContainTextAsync("等待送出與重試中的通知也會改送");
        foreach (var field in new[] { Field(page, "ntfy Token"), id, secret })
            await Expect(field).ToHaveAttributeAsync("required", "");
        await Field(page, "ntfy 伺服器網址").FillAsync("https://ntfy.example.com");
        await access.UncheckAsync();
        await Expect(page.Locator("form")).ToContainTextAsync("會清除已保存的 Client ID");
        await page.GetByLabel("啟用通知").UncheckAsync();
        await Expect(page.Locator("form")).ToContainTextAsync("停用後不會送出任何提醒");
        await Button(page, "儲存設定").ClickAsync();
        await Expect(Status(page).First).ToContainTextAsync("通知目前已停用");
        Assert.Equal("1", _app.Sql<string>("SELECT AccessClientId IS NULL AND AccessClientSecret IS NULL FROM NotificationSettings"));
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 通知設定的版本衝突不覆蓋_測試也不執行()
    {
        await _app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        var page = await OpenNotifications();
        await _app.Configure(topic: "changed");
        await Button(page, "傳送測試通知").ClickAsync();
        await InDialog(page, "傳送測試通知").ClickAsync();
        await Expect(Status(page).First).ToContainTextAsync("沒有執行測試");
        await Expect(Dialog(page)).ToBeHiddenAsync();
        await Expect(Field(page, "Topic")).ToHaveValueAsync("changed");
        Assert.Empty(_app.Ntfy.Requests);
        await _app.Configure(topic: "again");
        await Field(page, "Topic").FillAsync("mine");
        await Button(page, "儲存設定").ClickAsync();
        await Expect(Status(page).First).ToContainTextAsync("沒有儲存");
        await Expect(Field(page, "Topic")).ToHaveValueAsync("again");
    }

    [Fact]
    public async Task 只用鍵盤即可設定通知_三種外觀的文字都可辨識()
    {
        var page = await OpenNotifications();
        await page.GetByLabel("啟用通知").FocusAsync();
        await page.Keyboard.PressAsync("Space");
        foreach (var value in new[] { "http://ntfy", "todo", FakeNtfy.Token })
        {
            await page.Keyboard.PressAsync("Tab");
            await page.Keyboard.TypeAsync(value);
        }
        await page.Keyboard.PressAsync("Enter");
        await Expect(Status(page).First).ToContainTextAsync("通知目前啟用中");
        foreach (var (theme, dark, os) in new[] { ("深色", true, ColorScheme.Light), ("淺色", false, ColorScheme.Dark), ("跟隨系統", true, ColorScheme.Dark) })
        {
            await page.EmulateMediaAsync(new() { ColorScheme = os });
            await page.GetByLabel("外觀模式").SelectOptionAsync(theme);
            Assert.Equal(dark, await IsDark(page));
            // 說明文字與所在面板的對比至少 4.5:1
            Assert.True(await page.EvaluateAsync<double>("""
                () => {
                  const light = color => color.match(/\d+/g).slice(0, 3).map(v => (v /= 255) <= .04045 ? v / 12.92 : ((v + .055) / 1.055) ** 2.4)
                    .reduce((sum, v, i) => sum + v * [.2126, .7152, .0722][i], 0);
                  const [a, b] = [getComputedStyle(document.querySelector('label small')).color, getComputedStyle(document.querySelector('.panel')).backgroundColor].map(light);
                  return (Math.max(a, b) + .05) / (Math.min(a, b) + .05);
                }
                """) >= 4.5, theme);
        }
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 隔離時說明原因_不可修改與測試()
    {
        await _app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        _app.Settings = [.. _app.Settings, ("NextCueX:NotificationIsolation", "true")];
        _app.Restart();
        var page = await OpenNotifications();
        await Expect(page.Locator("#page")).ToContainTextAsync("通知隔離中");
        await Expect(Field(page, "ntfy 伺服器網址")).ToHaveValueAsync("http://ntfy");
        foreach (var control in new[] { Field(page, "ntfy 伺服器網址"), page.GetByLabel("啟用通知"), Button(page, "儲存設定"), Button(page, "測試連線"), Button(page, "傳送測試通知") })
            await Expect(control).ToBeDisabledAsync();
    }

    [Fact]
    public async Task 測試通知的回應遺失時_重試不會再發布一次()
    {
        await _app.Configure(false, "http://ntfy", "todo", FakeNtfy.Token);
        var page = await OpenNotifications();
        var lost = true;
        await page.RouteAsync("**/test-message", async route =>
        {
            if (!lost)
            {
                await route.ContinueAsync();
                return;
            }
            lost = false;
            await route.FetchAsync(new() { Url = route.Request.Url.Replace(TestApp.PageHost, "127.0.0.1"), Headers = Merge(await route.Request.AllHeadersAsync(), new Uri(_app.AdminUrl).Authority) });
            await route.AbortAsync();
        });
        await Button(page, "傳送測試通知").ClickAsync();
        await InDialog(page, "傳送測試通知").ClickAsync();
        await Expect(Dialog(page).GetByRole(AriaRole.Alert)).ToContainTextAsync("連不到服務");
        await InDialog(page, "傳送測試通知").ClickAsync();
        await Expect(Result(page)).ToContainTextAsync("已接受");
        Assert.Single(_app.Ntfy.Received);
    }
}
