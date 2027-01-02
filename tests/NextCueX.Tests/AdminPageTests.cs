using System.Net;
using Microsoft.Playwright;
using NextCueX.Core;
using static Microsoft.Playwright.Assertions;

namespace NextCueX.Tests;

/// <summary>以瀏覽器操作後台，並由 API 或資料庫核對實際結果。</summary>
public sealed partial class AdminPageTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    static readonly string[] Scripts = ["/admin/theme.js", "/admin/app.js", "/admin/js/api.js", "/admin/js/ui.js", "/admin/js/clients.js",
        "/admin/js/notifications.js", "/admin/js/summaries.js", "/admin/js/deliveries.js", "/admin/js/overview.js", "/admin/js/pages.js"];

    readonly TestApp _app = TestApp.ForAdmin();
    readonly List<string> _errors = [];

    public void Dispose() => _app.Dispose();

    /// <summary>開啟後台，時鐘與服務一致。</summary>
    async Task<IPage> Open(int width = 1280, string? script = null, string path = "/admin/", TestApp? app = null, string zone = "Asia/Taipei", int height = 844)
    {
        var context = await chromium.Browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = width, Height = height }, IgnoreHTTPSErrors = true, Locale = "zh-TW", TimezoneId = zone,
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
    async Task<IPage> Login(int width = 1280, string? script = null, string zone = "Asia/Taipei", int height = 844)
    {
        var page = await Open(width, script, zone: zone, height: height);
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
        foreach (var name in new[] { "總覽", "通知設定", "摘要排程", "投遞診斷", "操作紀錄", "帳號設定" })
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
        await Expect(totals).ToHaveTextAsync("全部 Client4啟用中4已停用0可寫入3唯讀1");
        await Expect(page.Locator("main")).ToContainTextAsync("最近存取：chatgpt，2 分鐘前");

        await Link(page, "Client 管理").ClickAsync();
        await Expect(Row(page, "claude")).ToContainTextAsync("尚未存取");
        await Side(page).GetByRole(AriaRole.Button, new() { Name = "停用" }).ClickAsync();
        await InDialog(page, "停用").ClickAsync();
        await Expect(Row(page, "chatgpt")).ToContainTextAsync("已停用");
        await Access(TestApp.ChatGpt.Token);
        await Link(page, "總覽").ClickAsync();
        await Expect(totals).ToHaveTextAsync("全部 Client4啟用中3已停用1可寫入2唯讀1");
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

    /// <summary>準備投遞紀錄：早報第四次才成功，提醒逾三次仍失敗。時鐘停在台北 2026-12-27（週日）09:10。</summary>
    async Task PrepareDeliveries()
    {
        _app.Settings = [.. _app.Settings, ("NextCueX:Summary:Daily", "true")];
        await _app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        _app.Restart();
        await _app.Send(HttpMethod.Post, "/api/reminders", new { requestId = "r1", taskId = await _app.Add("機密標題"), remindAt = "2026-12-27T09:00:00+08:00" }, HttpStatusCode.Created);
        foreach (var (time, status) in new[]
        {
            ("08:00", HttpStatusCode.Forbidden), ("08:01", HttpStatusCode.GatewayTimeout), ("08:03", HttpStatusCode.TooManyRequests), ("08:07", HttpStatusCode.OK),
            ("09:00", HttpStatusCode.InternalServerError), ("09:01", HttpStatusCode.InternalServerError), ("09:03", HttpStatusCode.Unauthorized),
        })
        {
            (_app.Clock.Now, _app.Ntfy.Status) = (DateTimeOffset.Parse($"2026-12-27T{time}:00+08:00"), status);
            await _app.Dispatch();
        }
        _app.Clock.Now = DateTimeOffset.Parse("2026-12-27T09:05:00+08:00");
    }

    static ILocator Delivery(IPage page, string kind) => page.Locator(".deliveries > li", new() { Has = page.Locator("b", new() { HasTextRegex = new($"^{kind}$") }) });

    [Theory]
    [InlineData(320)]
    [InlineData(1280)]
    public async Task 投遞診斷顯示現況_中斷_歷程與下次重試_不含待辦內容(int width)
    {
        await PrepareDeliveries();
        var page = await Login(width);
        await Link(page, "投遞診斷").ClickAsync();
        var now = page.Locator("section", new() { Has = page.GetByRole(AriaRole.Heading, new() { Name = "目前狀況" }) });
        await Expect(now).ToContainTextAsync("待送提醒1 筆");
        await Expect(now).ToContainTextAsync("連續失敗1 筆已有 3 次以上未確認成功，仍待重試");
        await Expect(now).ToContainTextAsync("最近一次 ntfy 接受12/27 08:07");
        await Expect(now).ToContainTextAsync("最近一次結果未知12/27 08:01");
        var outages = page.Locator("section", new() { Has = page.GetByRole(AriaRole.Heading, new() { Name = "觀測到的中斷" }) }).Locator("li");
        await Expect(outages).ToHaveCountAsync(2);
        await Expect(outages.Nth(0)).ToContainTextAsync("12/27 09:00尚未觀測到恢復確定未送出 3 次");
        await Expect(outages.Nth(1)).ToContainTextAsync("12/27 08:007 分鐘後恢復確定未送出 2 次，結果未知 1 次");

        await Expect(Delivery(page, "提醒")).ToContainTextAsync("連續失敗");
        await Expect(Delivery(page, "提醒")).ToContainTextAsync("下次嘗試 12/27 09:07");
        await Expect(Delivery(page, "早報")).ToContainTextAsync("嘗試 4 次，重試 3 次");
        await Expect(Delivery(page, "早報")).Not.ToContainTextAsync("連續失敗");
        await FitsWidth(page);

        // 以鍵盤展開
        await Delivery(page, "早報").Locator("summary").FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        await Expect(Delivery(page, "早報").Locator(".attempts li")).ToHaveTextAsync([
            new System.Text.RegularExpressions.Regex("第 1 次.*12/27 08:00.*確定未送出：驗證或授權遭拒"), new("第 2 次.*結果未知：伺服器回應錯誤"),
            new("第 3 次.*確定未送出：請求過於頻繁"), new("第 4 次.*12/27 08:07.*ntfy 已接受")]);
        await Expect(Delivery(page, "早報")).ToContainTextAsync("首次失敗 7 分鐘後，由 ntfy 接受");
        await Delivery(page, "提醒").Locator("summary").ClickAsync();
        await Expect(Delivery(page, "提醒")).ToContainTextAsync("這筆尚未觀測到恢復");
        await FitsWidth(page);
        var text = await page.Locator("main").InnerTextAsync();
        Assert.DoesNotContain("機密", text);
        Assert.DoesNotContain("http://ntfy", text);
        Assert.DoesNotContain("已送達手機", text);
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 投遞診斷可篩選與換頁_日期留空為全部期間()
    {
        await PrepareDeliveries();
        for (var i = 0; i < 60; i++)
            _app.Execute($"INSERT INTO Deliveries (Key, Kind, ScheduledAtUtc, Status, Attempts) VALUES ('w{i}', 'Weekly', '2026-11-01T12:{i:00}:00Z', 'Sent', 1)");
        var page = await Login();
        await Link(page, "投遞診斷").ClickAsync();
        await Expect(page.GetByText("共 2 筆，第 1 頁，共 1 頁")).ToBeVisibleAsync();
        await Expect(page.GetByLabel("排定日期從")).ToHaveValueAsync("2026-12-21");
        await Expect(page.GetByLabel("到", new() { Exact = true })).ToHaveValueAsync("2026-12-27");

        await page.GetByLabel("最近失敗").SelectOptionAsync("請求過於頻繁");
        await Button(page, "查詢").ClickAsync();
        await Expect(page.GetByText("共 1 筆，第 1 頁，共 1 頁")).ToBeVisibleAsync();
        await Expect(Delivery(page, "早報")).ToBeVisibleAsync();
        await page.GetByLabel("最近失敗").SelectOptionAsync("全部");
        await page.GetByLabel("排定日期從").FillAsync("");
        await page.GetByLabel("到", new() { Exact = true }).FillAsync("");
        await Button(page, "查詢").ClickAsync();
        await Expect(page.GetByText("共 62 筆，第 1 頁，共 2 頁")).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Row, new() { Name = "週報" }).GetByRole(AriaRole.Cell)).ToHaveTextAsync(["60", "0", "0", "0"]);
        await Expect(Button(page, "上一頁")).ToBeDisabledAsync();
        // 尚未送出的修改不影響換頁
        await page.GetByLabel("類型").SelectOptionAsync("早報");
        await Button(page, "下一頁").ClickAsync();
        await Expect(page.GetByText("共 62 筆，第 2 頁，共 2 頁")).ToBeFocusedAsync();
        await Expect(page.Locator(".deliveries > li")).ToHaveCountAsync(12);
        await Delivery(page, "週報").First.Locator("summary").ClickAsync();
        await Expect(Delivery(page, "週報").First).ToContainTextAsync("較早的 1 次嘗試沒有歷程");

        await page.GetByLabel("狀態").SelectOptionAsync("未送出");
        await Button(page, "查詢").ClickAsync();
        await Expect(page.GetByText("沒有符合條件的投遞紀錄")).ToBeVisibleAsync();
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 投遞診斷在停用時標明暫停_查詢失敗時不留下舊結果()
    {
        await PrepareDeliveries();
        await _app.Configure(enabled: false);
        var page = await Login();
        await Link(page, "投遞診斷").ClickAsync();
        await Expect(page.GetByText("通知已停用，不會送出任何通知")).ToBeVisibleAsync();
        await Expect(Delivery(page, "提醒")).ToContainTextAsync("已暫停重試");
        await Expect(Delivery(page, "提醒")).Not.ToContainTextAsync("下次嘗試");

        await page.RouteAsync("**/deliveries/stats*", route => route.AbortAsync());
        await Button(page, "查詢").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Alert)).ToContainTextAsync("連不到服務");
        await Expect(page.Locator(".deliveries")).ToHaveCountAsync(0);
        await Expect(page.GetByText("目前狀況")).ToHaveCountAsync(0);
        await page.UnrouteAsync("**/deliveries/stats*");
        await Button(page, "查詢").ClickAsync();
        await Expect(Delivery(page, "提醒")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task 投遞診斷在隔離時標明暫停_送出途中中斷的嘗試如實顯示()
    {
        await PrepareDeliveries();
        _app.Ntfy.During = () => throw new InvalidOperationException("模擬程式終止");
        _app.Clock.Now = DateTimeOffset.Parse("2026-12-27T09:07:00+08:00");
        await Assert.ThrowsAsync<InvalidOperationException>(_app.Dispatch);
        _app.Settings = [.. _app.Settings, ("NextCueX:NotificationIsolation", "true")];
        _app.Restart();
        var page = await Login();
        await Link(page, "投遞診斷").ClickAsync();
        await Expect(page.GetByText("通知隔離中，不會送出任何通知")).ToBeVisibleAsync();
        await Expect(Delivery(page, "提醒")).ToContainTextAsync("已暫停重試");
        await Delivery(page, "提醒").Locator("summary").ClickAsync();
        await Expect(Delivery(page, "提醒").Locator(".attempts li").Last).ToContainTextAsync("尚未結算，可能正在送出，也可能已經中斷");
        await Expect(Delivery(page, "提醒").Locator(".attempts li").Last).Not.ToContainTextAsync("結果未知");
    }

    [Fact]
    public async Task 投遞診斷較早的請求失敗時_不影響較新的查詢結果()
    {
        await PrepareDeliveries();
        for (var i = 0; i < 60; i++)
            _app.Execute($"INSERT INTO Deliveries (Key, Kind, ScheduledAtUtc, Status, Attempts) VALUES ('w{i}', 'Weekly', '2026-12-26T12:{i:00}:00Z', 'Sent', 1)");
        var page = await Login();
        await Link(page, "投遞診斷").ClickAsync();
        var release = new TaskCompletionSource();
        await page.RouteAsync("**/deliveries?*page=2", async route => { await release.Task; await route.AbortAsync(); });
        await Button(page, "下一頁").ClickAsync();
        await page.GetByLabel("類型").SelectOptionAsync("早報");
        await Button(page, "查詢").ClickAsync();
        await Expect(page.GetByText("共 1 筆，第 1 頁，共 1 頁")).ToBeVisibleAsync();
        var failed = new TaskCompletionSource();
        page.RequestFailed += (_, _) => failed.TrySetResult();
        release.SetResult();
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await page.EvaluateAsync("() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)))");
        await Expect(page.GetByRole(AriaRole.Alert)).ToHaveTextAsync("");
        await Expect(page.GetByText("共 1 筆，第 1 頁，共 1 頁")).Not.ToBeFocusedAsync();
    }

    [Fact]
    public async Task 投遞診斷載入後又有新的嘗試_展開時仍正確說明缺少的歷程()
    {
        await PrepareDeliveries();
        _app.Execute("DELETE FROM DeliveryAttempts WHERE DeliveryId=2 AND Number=1"); // 代表升級前的嘗試
        var page = await Login();
        await Link(page, "投遞診斷").ClickAsync();
        await Expect(Delivery(page, "提醒")).ToContainTextAsync("歷程不全");
        (_app.Clock.Now, _app.Ntfy.Status) = (DateTimeOffset.Parse("2026-12-27T09:07:00+08:00"), HttpStatusCode.OK);
        await _app.Dispatch();
        await Delivery(page, "提醒").Locator("summary").ClickAsync();
        await Expect(Delivery(page, "提醒").Locator(".attempts li")).ToHaveCountAsync(3);
        await Expect(Delivery(page, "提醒")).ToContainTextAsync("較早的 1 次嘗試沒有歷程");
        await Expect(Delivery(page, "提醒")).ToContainTextAsync("有紀錄的首次失敗 6 分鐘後");
    }

    /// <summary>登入並開啟摘要排程。</summary>
    async Task<IPage> OpenSummaries(int width = 1280)
    {
        var page = await Login(width);
        await Link(page, "摘要排程").ClickAsync();
        await Expect(Button(page, "儲存排程")).ToBeVisibleAsync();
        return page;
    }

    static ILocator Plan(IPage page, string kind) => page.GetByRole(AriaRole.Group, new() { Name = kind, Exact = true });
    static ILocator Upcoming(IPage page, string kind) => page.Locator(".upcoming > div", new() { Has = page.Locator("dt", new() { HasTextRegex = new($"^{kind}$") }) });

    [Theory]
    [InlineData(320)]
    [InlineData(1280)]
    public async Task 摘要排程可設定_預告_預覽與試送_不顯示待辦內容(int width)
    {
        await _app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        await _app.Add("機密標題", new { dueDate = "2026-12-22" });
        var page = await OpenSummaries(width);
        await Expect(page.Locator("form")).ToContainTextAsync("目前沿用部署設定");
        await Expect(Upcoming(page, "早報")).ToContainTextAsync("未開啟");
        var (daily, weekly, evening) = (Plan(page, "早報"), Plan(page, "週報"), Plan(page, "晚間回顧"));
        await daily.GetByLabel("啟用早報").CheckAsync();
        foreach (var day in new[] { "一", "二", "三", "四", "日" })
            await daily.GetByLabel($"週{day}", new() { Exact = true }).UncheckAsync();
        await daily.GetByLabel("週六、週日的時間").FillAsync("10:00");
        await daily.GetByLabel("沒有事項時不傳送").CheckAsync();
        await weekly.GetByLabel("啟用週報").CheckAsync();
        await weekly.GetByLabel("每週").SelectOptionAsync("週五");
        await evening.GetByLabel("啟用晚間回顧").CheckAsync();
        await Button(page, "預覽").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Alert).Last).ToContainTextAsync("尚未儲存");

        await Button(page, "儲存排程").ClickAsync();
        await Expect(Status(page).First).ToContainTextAsync("已儲存");
        await Expect(Button(page, "儲存排程")).ToBeFocusedAsync();
        await Expect(page.Locator("form")).Not.ToContainTextAsync("目前沿用部署設定");
        Assert.Equal("""1|{"enabled":true,"days":["Friday","Saturday"],"time":"08:00","weekendTime":"10:00","skipEmpty":true}|{"enabled":true,"days":["Friday"],"time":"20:00","skipEmpty":false}""",
            _app.Sql<string>("SELECT Version || '|' || Daily || '|' || Weekly FROM SummarySettings"));
        await Expect(Upcoming(page, "早報")).ToContainTextAsync("12/25 08:00（週五）");
        await Expect(Upcoming(page, "週報")).ToContainTextAsync("12/25 20:00（週五）");
        await Expect(Upcoming(page, "晚間回顧")).ToContainTextAsync("12/22 20:00（週二）");
        await FitsWidth(page);

        await page.GetByLabel("報別").SelectOptionAsync("晚間回顧");
        await Button(page, "預覽").ClickAsync();
        await Expect(Result(page)).ToContainTextAsync("模擬晚間回顧，期間 12/22，共 1 筆：當日到期未完成 1 筆");
        Assert.Empty(_app.Ntfy.Requests);
        await Button(page, "傳送模擬摘要").ClickAsync();
        await Expect(Dialog(page)).ToContainTextAsync("「todo」");
        await Expect(Dialog(page)).ToContainTextAsync("晚間回顧");
        await InDialog(page, "取消").ClickAsync();
        Assert.Empty(_app.Ntfy.Requests);
        await Button(page, "傳送模擬摘要").ClickAsync();
        await InDialog(page, "傳送模擬摘要").ClickAsync();
        await Expect(Result(page)).ToContainTextAsync("不代表手機已收到");
        Assert.StartsWith("【測試】晚間回顧", (string)Assert.Single(_app.Ntfy.Received)["title"]!);
        Assert.DoesNotContain("機密", await page.ContentAsync());
        Assert.DoesNotContain(FakeNtfy.Token, await page.ContentAsync());
        await FitsWidth(page);

        await Link(page, "操作紀錄").ClickAsync();
        await Expect(page.Locator(".entry").Nth(0)).ToContainTextAsync("傳送模擬摘要「摘要排程」晚間回顧範例");
        await Expect(page.Locator(".entry").Nth(1)).ToContainTextAsync("編輯「摘要排程」版本 1；早報：啟用，週五六");
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 摘要排程沒有選星期時指出位置_停用的報別不檢查()
    {
        var page = await OpenSummaries();
        var daily = Plan(page, "早報");
        foreach (var day in "一二三四五六日")
            await daily.GetByLabel($"週{day}", new() { Exact = true }).UncheckAsync();
        await daily.GetByLabel("啟用早報").CheckAsync();
        await Button(page, "儲存排程").ClickAsync();
        await Expect(daily.GetByLabel("週一", new() { Exact = true })).ToBeFocusedAsync();
        await Expect(daily.GetByLabel("週一", new() { Exact = true })).ToHaveAccessibleDescriptionAsync("請至少選擇一天。");
        Assert.Equal(0, _app.Sql<int>("SELECT COUNT(*) FROM SummarySettings"));
        await daily.GetByLabel("啟用早報").UncheckAsync();
        await Button(page, "儲存排程").ClickAsync();
        await Expect(Status(page).First).ToContainTextAsync("已儲存");
        await Expect(daily.GetByText("請至少選擇一天")).ToHaveCountAsync(0);
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 摘要排程的版本衝突不覆蓋_預告讀取失敗不影響設定()
    {
        await _app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        var page = await Login();
        await page.RouteAsync("**/summaries/next", route => route.AbortAsync());
        await Link(page, "摘要排程").ClickAsync();
        await Expect(page.GetByText("無法讀取下一次的時間")).ToBeVisibleAsync();
        await Expect(page.Locator(".upcoming")).ToHaveCountAsync(0);
        await page.UnrouteAsync("**/summaries/next");
        await _app.Schedule(evening: new() { Enabled = true, Days = [DayOfWeek.Monday], Time = new(21, 0), SkipEmpty = false });
        await Plan(page, "早報").GetByLabel("啟用早報").CheckAsync();
        await Button(page, "儲存排程").ClickAsync();
        await Expect(Status(page).First).ToContainTextAsync("沒有儲存");
        await Expect(Plan(page, "晚間回顧").GetByLabel("啟用晚間回顧")).ToBeCheckedAsync();
        await Expect(Plan(page, "早報").GetByLabel("啟用早報")).Not.ToBeCheckedAsync();
        await Expect(Upcoming(page, "晚間回顧")).ToContainTextAsync("12/28 21:00（週一）");

        await _app.Configure(topic: "changed"); // 目的地已改變時不試送
        await Button(page, "傳送模擬摘要").ClickAsync();
        await InDialog(page, "傳送模擬摘要").ClickAsync();
        await Expect(Status(page).First).ToContainTextAsync("沒有傳送");
        Assert.Empty(_app.Ntfy.Requests);
    }

    [Fact]
    public async Task 摘要排程在通知停用與隔離時分別說明原因()
    {
        await _app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        await _app.Schedule(new() { Enabled = true, Days = [DayOfWeek.Monday], Time = new(8, 0), SkipEmpty = true });
        await _app.Configure(enabled: false);
        var page = await OpenSummaries();
        await Expect(page.GetByText("通知已停用，不會排定摘要")).ToBeVisibleAsync();
        await Expect(Upcoming(page, "早報")).ToContainTextAsync("已暫停");
        await Expect(Upcoming(page, "週報")).ToContainTextAsync("未開啟");
        await Button(page, "預覽").ClickAsync();
        await Expect(Result(page)).ToContainTextAsync("沒有任何事項。依設定略過空報，不會送出");
        await Button(page, "傳送模擬摘要").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Alert).Last).ToContainTextAsync("通知已停用");

        _app.Settings = [.. _app.Settings, ("NextCueX:NotificationIsolation", "true")];
        _app.Restart();
        page = await OpenSummaries();
        await Expect(page.Locator("#page")).ToContainTextAsync("通知隔離中");
        foreach (var control in new[] { Plan(page, "早報").GetByLabel("啟用早報"), Button(page, "儲存排程"), Button(page, "傳送模擬摘要") })
            await Expect(control).ToBeDisabledAsync();
        await Button(page, "預覽").ClickAsync();
        await Expect(Result(page)).ToContainTextAsync("沒有任何事項");
        Assert.Empty(_app.Ntfy.Requests);
    }

    [Fact]
    public async Task 本期已處理時說明改由下一期開始_投遞診斷標明空報已略過()
    {
        await _app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        await _app.Schedule(new() { Enabled = true, Days = [DayOfWeek.Tuesday], Time = new(9, 0), SkipEmpty = true });
        await _app.Dispatch();
        var page = await OpenSummaries();
        await Plan(page, "早報").GetByLabel("週一至週五的時間").FillAsync("18:00");
        await Button(page, "儲存排程").ClickAsync();
        await Expect(Upcoming(page, "早報")).ToContainTextAsync("12/29 18:00（週二）這一期已經處理過，改由下一期開始");
        await Link(page, "投遞診斷").ClickAsync();
        await Expect(Delivery(page, "早報")).ToContainTextAsync("空報已略過");
        await Expect(Delivery(page, "早報")).ToContainTextAsync("未送出");
        await page.GetByLabel("類型").SelectOptionAsync("晚間回顧");
        await Button(page, "查詢").ClickAsync();
        await Expect(page.GetByText("沒有符合條件的投遞紀錄")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task 摘要排程預覽途中切換報別_不顯示前一種報別的結果()
    {
        var page = await OpenSummaries();
        var release = new TaskCompletionSource();
        await page.RouteAsync("**/summaries/Daily/preview", async route => { await release.Task; await route.ContinueAsync(); });
        await Button(page, "預覽").ClickAsync();
        await page.GetByLabel("報別").SelectOptionAsync("週報");
        await page.RunAndWaitForResponseAsync(() => { release.SetResult(); return Task.CompletedTask; }, "**/summaries/Daily/preview");
        await Expect(Button(page, "預覽")).ToBeEnabledAsync();
        await Expect(Result(page)).ToHaveTextAsync("");
        await Button(page, "預覽").ClickAsync();
        await Expect(Result(page)).ToContainTextAsync("模擬週報，期間為下週 12/28–01/03");
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 模擬摘要的回應遺失時_重試不會再發布一次()
    {
        await _app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        var page = await OpenSummaries();
        var lost = true;
        await page.RouteAsync("**/summaries/test-message", async route =>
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
        await Button(page, "傳送模擬摘要").ClickAsync();
        await InDialog(page, "傳送模擬摘要").ClickAsync();
        await Expect(Dialog(page).GetByRole(AriaRole.Alert)).ToContainTextAsync("連不到服務");
        await InDialog(page, "傳送模擬摘要").ClickAsync();
        await Expect(Result(page)).ToContainTextAsync("已接受");
        Assert.Single(_app.Ntfy.Received);
    }

    [Theory]
    [InlineData(320)]
    [InlineData(1280)]
    public async Task 投遞診斷分開顯示開始與尚未結算的次數_第三次還沒有結果時不列為連續失敗(int width)
    {
        await _app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        await _app.Send(HttpMethod.Post, "/api/reminders", new { requestId = "r1", taskId = await _app.Add("備份"), remindAt = "2026-12-22T09:10:00+08:00" }, HttpStatusCode.Created);
        _app.Ntfy.Down = true;
        foreach (var minute in new[] { 10, 11 })
        {
            _app.Clock.Now = DateTimeOffset.Parse($"2026-12-22T09:{minute}:00+08:00");
            await _app.Dispatch();
        }
        _app.Ntfy.Down = false;
        _app.Clock.Now = DateTimeOffset.Parse("2026-12-22T09:13:00+08:00");
        var page = await Login(width);
        _app.Ntfy.LoseResponse = true;
        _app.Ntfy.During = async () =>
        {
            await Link(page, "投遞診斷").ClickAsync();
            await Expect(Delivery(page, "提醒")).ToContainTextAsync("嘗試 3 次，重試 2 次，其中 1 次尚未結算");
            await Expect(Delivery(page, "提醒")).Not.ToContainTextAsync("連續失敗");
            await Expect(page.Locator(".facts")).ToContainTextAsync("連續失敗沒有");
            await Delivery(page, "提醒").Locator("summary").ClickAsync();
            await Expect(Delivery(page, "提醒").Locator(".attempts li").Last).ToContainTextAsync("尚未結算");
            await FitsWidth(page);
        };
        await _app.Dispatch();
        await Button(page, "查詢").ClickAsync();
        await Expect(Delivery(page, "提醒")).ToContainTextAsync("連續失敗");
        await Expect(Delivery(page, "提醒")).ToContainTextAsync("結果未知");
        await Expect(Delivery(page, "提醒")).Not.ToContainTextAsync("尚未結算");
        await Expect(page.Locator(".facts")).ToContainTextAsync("1 筆已有 3 次以上未確認成功，仍待重試");
        await FitsWidth(page);
        Assert.Empty(_errors);
    }

    [Theory]
    [InlineData(320)]
    [InlineData(1280)]
    public async Task 投遞診斷的摘要已過補送時間時_不顯示下次嘗試或暫停重試(int width)
    {
        await _app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        await _app.Schedule(new() { Enabled = true, Days = [DayOfWeek.Tuesday], Time = new(9, 0), SkipEmpty = false },
            evening: new() { Enabled = true, Days = [DayOfWeek.Tuesday], Time = new(9, 0), SkipEmpty = false });
        _app.Clock.Now = DateTimeOffset.Parse("2026-12-22T12:50:00+08:00");
        _app.Ntfy.During = () =>
        {
            _app.Ntfy.Status = _app.Ntfy.Received.Count == 1 ? HttpStatusCode.InternalServerError : HttpStatusCode.GatewayTimeout;
            return Task.CompletedTask;
        };
        await _app.Dispatch();
        _app.Clock.Now = DateTimeOffset.Parse("2026-12-22T13:00:00+08:00");
        var page = await Login(width);
        await Link(page, "投遞診斷").ClickAsync();
        async Task Check()
        {
            foreach (var (kind, state) in new[] { ("早報", "等待送出"), ("晚間回顧", "結果未知") })
            {
                await Expect(Delivery(page, kind)).ToContainTextAsync(state);
                await Expect(Delivery(page, kind)).ToContainTextAsync("已過補送時間，不再嘗試");
                await Expect(Delivery(page, kind)).Not.ToContainTextAsync("下次嘗試");
                await Expect(Delivery(page, kind)).Not.ToContainTextAsync("已暫停重試");
            }
            await FitsWidth(page);
        }
        await Check();
        await _app.Configure(enabled: false);
        await Button(page, "查詢").ClickAsync();
        await Expect(page.GetByText("通知已停用，不會送出任何通知")).ToBeVisibleAsync();
        await Check();
        await _app.Configure(enabled: true);
        await _app.Dispatch();
        await Button(page, "查詢").ClickAsync();
        await Expect(Delivery(page, "早報")).ToContainTextAsync("未送出");
        await Expect(Delivery(page, "晚間回顧")).ToContainTextAsync("結果未知");
        Assert.Equal(2, _app.Ntfy.Received.Count);
        Assert.Empty(_errors);
    }

    /// <summary>投遞與嘗試的完整內容，用來確認預覽沒有寫入。</summary>
    string DeliveryRows() => _app.Sql<string>("SELECT (SELECT group_concat(Key || Status || Attempts || ifnull(NextAttemptAtUtc, '-')) FROM Deliveries) || (SELECT COUNT(*) FROM DeliveryAttempts)");

    [Theory]
    [InlineData("報別關閉")]
    [InlineData("通知停用")]
    [InlineData("隔離")]
    public async Task 空報預覽以條件說明_不宣稱會傳送_也不新增投遞(string reason)
    {
        await _app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        SummaryPlan Plan(DayOfWeek day) => new() { Enabled = reason != "報別關閉", Days = [day], Time = new(20, 0), SkipEmpty = false };
        await _app.Schedule(Plan(DayOfWeek.Friday), Plan(DayOfWeek.Friday), Plan(DayOfWeek.Friday));
        if (reason == "通知停用")
            await _app.Configure(enabled: false);
        if (reason == "隔離")
        {
            _app.Settings = [.. _app.Settings, ("NextCueX:NotificationIsolation", "true")];
            _app.Restart();
        }
        var page = await OpenSummaries(320);
        foreach (var (kind, period) in new[] { ("早報", "期間 12/22"), ("週報", "期間為下週 12/28–01/03"), ("晚間回顧", "期間 12/22") })
        {
            await page.GetByLabel("報別").SelectOptionAsync(kind);
            await Button(page, "預覽").ClickAsync();
            await Expect(Result(page)).ToHaveTextAsync($"以台北今天（12/22）模擬{kind}，{period}，沒有任何事項。若報別與通知都已啟用且沒有隔離，空報會送出一則提示。");
        }
        await FitsWidth(page);
        Assert.Empty(_app.Ntfy.Requests);
        Assert.Equal(0, _app.Sql<int>("SELECT COUNT(*) FROM Deliveries"));
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 凌晨預覽以今天模擬_昨天待補送的摘要不受影響()
    {
        await _app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        await _app.Add("機密標題", new { dueDate = "2026-12-22" });
        await _app.Schedule(new() { Enabled = true, Days = [DayOfWeek.Tuesday], Time = new(23, 0), SkipEmpty = true },
            weekly: new() { Enabled = true, Days = [DayOfWeek.Friday], Time = new(20, 0), SkipEmpty = true });
        _app.Ntfy.Down = true;
        _app.Clock.Now = DateTimeOffset.Parse("2026-12-23T01:00:00+08:00");
        await _app.Dispatch();
        _app.Ntfy.Down = false;
        var before = DeliveryRows();
        var page = await OpenSummaries();
        await Expect(page.Locator("main")).ToContainTextAsync("不代表先前期別補送的內容");
        await Button(page, "預覽").ClickAsync();
        await Expect(Result(page)).ToHaveTextAsync("以台北今天（12/23）模擬早報，期間 12/23，共 1 筆：逾期 1 筆。空報偏好為略過。");
        await page.GetByLabel("報別").SelectOptionAsync("週報");
        await Button(page, "預覽").ClickAsync();
        await Expect(Result(page)).ToContainTextAsync("期間為下週 12/28–01/03");
        await _app.SetStatus(1, 1, "Done");
        await page.GetByLabel("報別").SelectOptionAsync("早報");
        await Button(page, "預覽").ClickAsync();
        await Expect(Result(page)).ToHaveTextAsync("以台北今天（12/23）模擬早報，期間 12/23，沒有任何事項。依設定略過空報，不會送出。");
        Assert.Empty(_app.Ntfy.Requests);
        Assert.Equal(before, DeliveryRows());
        Assert.DoesNotContain("機密", await page.ContentAsync());

        await _app.SetStatus(1, 2, "Todo");
        _app.Clock.Now = DateTimeOffset.Parse("2026-12-23T01:01:00+08:00");
        await _app.Dispatch();
        Assert.Equal(["早報 12/22 週二|【期間內到期】1 筆\n・機密標題"], _app.Ntfy.Messages);
        Assert.Empty(_errors);
    }
}
