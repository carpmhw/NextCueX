using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace NextCueX.Tests;

/// <summary>所有案例共用一個瀏覽器，各自使用獨立的瀏覽資料。</summary>
public sealed class Chromium : IAsyncLifetime
{
    IPlaywright? _playwright;

    public IBrowser Browser { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        _playwright = await Playwright.CreateAsync();
        Browser = await _playwright.Chromium.LaunchAsync(new() { Args = [$"--host-resolver-rules=MAP {TestApp.PageHost} 127.0.0.1"] });
    }

    public async Task DisposeAsync()
    {
        await Browser.DisposeAsync();
        _playwright!.Dispose();
    }
}

/// <summary>以手機尺寸的瀏覽器操作真實服務，並由 API 或 MCP 核對實際儲存的內容。</summary>
public sealed partial class WorkspacePageTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    readonly TestApp _app = TestApp.ForBrowser();
    readonly List<string> _errors = [];

    public void Dispose() => _app.Dispose();

    [Fact]
    public async Task 品牌圖示隨系統配色切換且提供手機捷徑()
    {
        var page = await Open(320);
        await Expect(page.Locator("link[rel=apple-touch-icon]")).ToHaveAttributeAsync("href", "apple-touch-icon.png");
        await Expect(page.Locator("link[rel=icon][sizes='192x192']")).ToHaveAttributeAsync("href", "icon-192.png");
        foreach (var (scheme, file) in new[] { (ColorScheme.Light, "icon.svg"), (ColorScheme.Dark, "icon-dark.svg") })
        {
            await page.EmulateMediaAsync(new() { ColorScheme = scheme });
            await page.WaitForFunctionAsync("""
                file => {
                    const logo = document.querySelector('#login img');
                    return logo?.naturalWidth > 0 && logo.currentSrc.endsWith('/' + file);
                }
                """, file);
        }
    }

    [Fact]
    public async Task 重新整理後載入全部模組_日期與提示正常且沒有錯誤()
    {
        await _app.Add("明天到期", new { dueDate = "2026-12-23" });
        var page = await Login(320);
        page.Console += (_, message) => { if (message.Type == "error") _errors.Add(message.Text); };
        var loaded = new List<string>();
        page.Response += (_, response) =>
        {
            if (response.Request.ResourceType == "script")
                loaded.Add(new Uri(response.Url).AbsolutePath);
        };
        await page.ReloadAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "12/22（二）" })).ToBeVisibleAsync();
        Assert.Equal(WorkspaceTests.Scripts.Order(), loaded.Order());
        await Tab(page, "收件匣").ClickAsync();
        await Expect(Row(page, 1)).ToContainTextAsync("明天");
        await Button(page, "完成「明天到期」").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync("已完成「明天到期」");
        Assert.Empty(_errors);
    }

    /// <summary>開啟頁面，時鐘與服務一致。</summary>
    async Task<IPage> Open(int width = 390, string zone = "Asia/Taipei")
    {
        var context = await chromium.Browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = width, Height = 844 }, HasTouch = true, IsMobile = true, Locale = "zh-TW", TimezoneId = zone,
        });
        context.SetDefaultTimeout(5000);
        var page = await context.NewPageAsync();
        page.PageError += (_, error) => _errors.Add(error);
        await page.Clock.SetFixedTimeAsync(_app.Clock.Now.UtcDateTime);
        await page.GotoAsync(_app.PageUrl);
        return page;
    }

    /// <summary>輸入 token 登入，等到清單出現。</summary>
    async Task<IPage> Login(int width = 390, TestClient? client = null, string zone = "Asia/Taipei")
    {
        var page = await Open(width, zone);
        await page.GetByLabel("Token").FillAsync((client ?? TestApp.Phone).Token);
        await Button(page, "登入").ClickAsync();
        await Expect(Tab(page, "今天")).ToBeVisibleAsync();
        return page;
    }

    /// <summary>延後符合條件的第一個請求，直到回傳的動作被呼叫，用來重現回應先後交錯。</summary>
    static async Task<Action> Hold(IPage page, string url, string method = "GET")
    {
        var release = new TaskCompletionSource();
        var held = false;
        await page.RouteAsync(url, async route =>
        {
            if (!held && route.Request.Method == method)
            {
                held = true;
                await release.Task;
            }
            await route.ContinueAsync();
        });
        return release.SetResult;
    }

    /// <summary>代替瀏覽器送達服務並取得回應。測試網域只有瀏覽器認得，因此改用本機位址。</summary>
    static Task<IAPIResponse> Reach(IRoute route) => route.FetchAsync(new() { Url = route.Request.Url.Replace(TestApp.PageHost, "localhost") });

    // 以畫面上的名稱尋找元素，與使用者辨識的方式一致。
    static ILocator Button(IPage page, string name) => page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
    static ILocator Tab(IPage page, string name) => page.Locator("nav button", new() { HasText = name });
    static ILocator Row(IPage page, int id) => page.Locator($"[data-id='{id}'] .open");
    static ILocator Sheet(IPage page) => page.Locator("#sheet");
    static ILocator Save(IPage page) => Sheet(page).Locator("button[type=submit]");

    /// <summary>核對畫面上的編號，順序也須相同。</summary>
    static async Task Shows(IPage page, IEnumerable<int> ids) =>
        await page.WaitForFunctionAsync("ids => [...document.querySelectorAll('#list [data-id]')].map(row => row.dataset.id).join() === ids", string.Join(',', ids));

    static IEnumerable<int> Ids(JsonNode items) => items.AsArray().Select(i => (int)i!["id"]!);

    [Fact]
    public async Task 錯誤_token_不可登入_登入後重新整理仍有效_撤銷後要求重新登入()
    {
        var page = await Open();
        await page.GetByLabel("Token").FillAsync("wrong");
        await Button(page, "登入").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Alert)).ToContainTextAsync("token 不正確");

        await page.GetByLabel("Token").FillAsync($" {TestApp.Phone.Token} ");
        await Button(page, "登入").ClickAsync();
        await Expect(Tab(page, "今天")).ToBeVisibleAsync();
        await page.ReloadAsync();
        await Expect(Tab(page, "今天")).ToBeVisibleAsync();
        await Expect(page.Locator("#login")).ToBeHiddenAsync();

        await _app.Remove("phone");
        await page.ReloadAsync();
        await Expect(page.GetByLabel("Token")).ToBeVisibleAsync();
        Assert.Null(await page.EvaluateAsync<string?>("localStorage.getItem('token')"));
    }

    [Theory(DisplayName = "7.1 各分頁的編號、順序與筆數和 API 相同，且不需橫向捲動")]
    [InlineData(320)]
    [InlineData(390)]
    public async Task 分頁(int width)
    {
        await _app.Add("昨天到期而且標題非常長，需要換行才能完整顯示的一筆待辦事項", new { dueDate = "2026-12-21", project = "很長的專案名稱很長的專案名稱很長的專案名稱" });
        await _app.Add("更早到期", new { dueDate = "2026-12-01", status = "Todo", priority = "High" });
        await _app.Add("今天到期", new { dueDate = "2026-12-22" });
        await _app.Add("今天稍晚", new { dueAt = "2026-12-22T18:00:00+08:00", priority = "High" });
        await _app.Add("今天稍早已過", new { dueAt = "2026-12-22T08:00:00+08:00" });
        await _app.Add("進行中", new { status = "InProgress" });
        await _app.Add("等待中", new { status = "Waiting" });
        await _app.Add("過陣子再看", new { status = "Someday", dateHint = "過陣子", reviewDate = "2026-12-22" });
        await _app.Add("以後才回顧", new { reviewDate = "2026-12-30" });
        await _app.Add("單純的想法");
        await _app.Add("沒有日期的待辦", new { status = "Todo" });
        await _app.Add("下週到期", new { dueDate = "2026-12-29", status = "Todo" });
        var done = await _app.Add("已完成的事");
        await _app.SetStatus(done, 1, "Done");

        var groups = (await _app.Get("/api/summary"))["groups"]!.AsArray().ToDictionary(g => (string)g!["group"]!, g => Ids(g!["items"]!).ToArray());
        var page = await Login(width);

        // 核對編號、分頁上的件數，以及整頁寬度。
        async Task Check(string tab, int[] expected, int? count)
        {
            Assert.NotEmpty(expected);
            await Tab(page, tab).ClickAsync();
            await Shows(page, expected);
            Assert.Equal(expected.Length, await page.Locator("#list [data-id]").CountAsync());
            if (count is not null)
                await Expect(Tab(page, tab).Locator("small")).ToHaveTextAsync($"{count}");
            Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"), $"{tab} 需要橫向捲動");
        }

        await Check("今天", [.. groups["dueInPeriod"], .. groups["inProgress"], .. groups["waiting"]], groups["dueInPeriod"].Length);
        foreach (var (tab, view) in new[] { ("逾期", "overdue"), ("待回顧", "review") })
        {
            var list = await _app.Get($"/api/workspace/tasks?view={view}");
            await Check(tab, [.. Ids(list["items"]!)], (int)list["total"]!);
        }
        var inbox = await _app.Get("/api/tasks?status=Inbox");
        await Check("收件匣", [.. Ids(inbox["items"]!)], (int)inbox["total"]!);
        var open = await _app.Get("/api/tasks?status=Inbox&status=Todo&status=InProgress&status=Waiting&status=Someday");
        await Check("搜尋", [.. Ids(open["items"]!)], null);

        await page.GetByRole(AriaRole.Searchbox).FillAsync("已完成");
        await Shows(page, []);
        await FilterStatus(page).SelectOptionAsync("全部，含已結束");
        await Shows(page, [done]);

        await Tab(page, "逾期").ClickAsync();
        await Row(page, 1).ClickAsync();
        Assert.True(await Sheet(page).EvaluateAsync<bool>("d => d.scrollWidth <= innerWidth"), "編輯畫面需要橫向捲動");
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 返回鍵回到上一個分頁_重新整理停在原分頁()
    {
        var id = await _app.Add("更早到期", new { dueDate = "2026-12-01" });
        var page = await Login();
        await Tab(page, "逾期").ClickAsync();
        await Shows(page, [id]);
        await page.ReloadAsync();
        await Shows(page, [id]);
        await page.GoBackAsync();
        await Shows(page, []);
        await Expect(Tab(page, "今天")).ToHaveAttributeAsync("aria-current", "page");
    }

    [Fact]
    public async Task 搜尋結果超過一頁時可繼續顯示()
    {
        for (var i = 1; i <= 53; i++)
            await _app.Add($"待辦 {i}");
        var page = await Login();
        await Tab(page, "搜尋").ClickAsync();
        await Shows(page, Enumerable.Range(1, 50));
        await Button(page, "再顯示 3 件").ClickAsync();
        await Shows(page, Enumerable.Range(1, 53));
        await Tab(page, "收件匣").ClickAsync();
        await Expect(Button(page, "再顯示 3 件")).ToBeVisibleAsync();
    }

    [Fact(DisplayName = "7.2 手機新增的待辦可由 MCP 查到，編號相同，來源為手機")]
    public async Task 新增()
    {
        var page = await Login();
        await Button(page, "新增").ClickAsync();
        await Save(page).ClickAsync();
        await Expect(Sheet(page)).ToBeVisibleAsync(); // 標題必填
        await Sheet(page).GetByLabel("標題").FillAsync("<img src=x onerror=alert(1)> 買票");
        await page.GetByLabel("期限").FillAsync("2026-12-25");
        await page.GetByLabel("時刻").FillAsync("09:30");
        await Sheet(page).GetByLabel("專案").FillAsync("旅行");
        await Sheet(page).GetByLabel("備註").FillAsync("靠窗");
        await page.GetByText("重要", new() { Exact = true }).ClickAsync();
        await Save(page).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync("已新增");
        await Tab(page, "收件匣").ClickAsync();
        await Expect(Row(page, 1)).ToContainTextAsync("<img src=x onerror=alert(1)> 買票");

        await using var mcp = await _app.Mcp();
        var result = await mcp.CallToolAsync("list_tasks", new Dictionary<string, object?> { ["keyword"] = "買票" });
        var task = JsonNode.Parse(((ModelContextProtocol.Protocol.TextContentBlock)result.Content[0]).Text)!["items"]![0]!;
        Assert.Equal("1 2026-12-25T09:30:00+08:00 旅行 靠窗 High Inbox 1",
            $"{task["id"]} {task["dueAt"]} {task["project"]} {task["notes"]} {task["priority"]} {task["status"]} {task["version"]}");
        Assert.Equal("phone", (string?)(await _app.Events(1))[0]!["client"]);
        Assert.Empty(_errors);
    }

    [Fact(DisplayName = "7.2 AI 先修改後，手機儲存顯示衝突且不覆蓋，可重新讀取")]
    public async Task 衝突後重新讀取()
    {
        var id = await _app.Add("報價單", new { dueDate = "2026-12-22", notes = "原備註" });
        var page = await Login();
        await Row(page, id).ClickAsync();
        await Sheet(page).GetByLabel("標題").FillAsync("報價單第二版");
        await _app.Patch(id, 1, new { dueDate = "2026-12-27", notes = "AI 備註" }, http: _app.As(TestApp.ChatGpt));
        await Save(page).ClickAsync();

        var conflict = Sheet(page).GetByRole(AriaRole.Alert);
        await Expect(conflict).ToContainTextAsync("ChatGPT 在你編輯時改過這筆");
        foreach (var text in new[] { "報價單第二版", "12/27", "AI 備註", "沒有改" })
            await Expect(conflict).ToContainTextAsync(text);
        Assert.Equal("報價單 2", $"{(await _app.Task(id))["title"]} {(await _app.Task(id))["version"]}");

        await Button(page, "重新讀取，放棄我的修改").ClickAsync();
        await Expect(Sheet(page).GetByLabel("標題")).ToHaveValueAsync("報價單");
        await Expect(page.GetByLabel("期限")).ToHaveValueAsync("2026-12-27");
        Assert.Equal(2, (int)(await _app.Task(id))["version"]!);
    }

    [Fact]
    public async Task 衝突後可將自己的修改套用到最新內容_AI_的其他修改仍保留()
    {
        var id = await _app.Add("報價單", new { dueDate = "2026-12-22" });
        var page = await Login();
        await Row(page, id).ClickAsync();
        await Sheet(page).GetByLabel("標題").FillAsync("報價單第二版");
        await _app.Patch(id, 1, new { dueDate = "2026-12-27" });
        await Save(page).ClickAsync();
        await Button(page, "在最新內容上套用我的修改").ClickAsync();
        await Expect(Sheet(page).GetByLabel("標題")).ToHaveValueAsync("報價單第二版");
        await Save(page).ClickAsync();
        await Expect(Sheet(page)).ToBeHiddenAsync();
        var task = await _app.Task(id);
        Assert.Equal("報價單第二版 2026-12-27 3", $"{task["title"]} {task["dueDate"]} {task["version"]}");
    }

    [Fact]
    public async Task 編輯只送出改過的欄位_並可清空與改變狀態()
    {
        var id = await _app.Add("會議", new { dueAt = "2026-12-22T18:00:00+08:00", notes = "備註", project = "工作", status = "Todo", reviewDate = "2026-12-22" });
        var page = await Login();
        await Row(page, id).ClickAsync();
        await Expect(page.GetByLabel("時刻")).ToHaveValueAsync("18:00");
        await page.GetByLabel("時刻").FillAsync("");
        await Sheet(page).GetByLabel("備註").FillAsync("");
        await Sheet(page).GetByLabel("狀態").SelectOptionAsync("InProgress");
        await Save(page).ClickAsync();
        await Expect(Sheet(page)).ToBeHiddenAsync();

        var task = await _app.Task(id);
        Assert.Equal("2026-12-22   工作 InProgress 2026-12-22", $"{task["dueDate"]} {task["dueAt"]} {task["notes"]} {task["project"]} {task["status"]} {task["reviewDate"]}");
        Assert.Equal(["phone Updated", "phone StatusChanged"], (await _app.Events(id)).Skip(1).Select(e => $"{e!["client"]} {e["type"]}"));
        Assert.Equal(["dueAtUtc", "dueDate", "notes"], (await _app.Events(id))[1]!["changes"]!.AsObject().Select(c => c.Key).Order());
    }

    [Fact]
    public async Task 其他時區的期限以原時區編輯()
    {
        var id = await _app.Add("東京會議", new { dueAt = "2026-12-22T18:00:00+09:00", timeZone = "Asia/Tokyo" });
        var page = await Login();
        await Row(page, id).ClickAsync();
        await Expect(page.GetByLabel("時刻")).ToHaveValueAsync("18:00");
        await page.GetByLabel("時刻").FillAsync("19:00");
        await Save(page).ClickAsync();
        await Expect(Sheet(page)).ToBeHiddenAsync();
        Assert.Equal("2026-12-22T19:00:00+09:00 Asia/Tokyo", $"{(await _app.Task(id))["dueAt"]} {(await _app.Task(id))["timeZone"]}");
    }

    [Fact]
    public async Task 以後再說與待辦可連同期限一次轉換_原話在設定期限後清除()
    {
        var id = await _app.Add("讀書會", new { status = "Someday", dateHint = "過陣子", reviewDate = "2026-12-22" });
        var page = await Login();
        await Tab(page, "待回顧").ClickAsync();
        await Row(page, id).ClickAsync();
        await Expect(Sheet(page)).ToContainTextAsync("過陣子");
        await page.GetByLabel("期限").FillAsync("2026-12-22");
        await Save(page).ClickAsync();
        await Expect(Sheet(page).GetByRole(AriaRole.Alert)).ToContainTextAsync("「以後再說」不能有期限");
        await Sheet(page).GetByLabel("狀態").SelectOptionAsync("Todo");
        await Save(page).ClickAsync();
        await Expect(Sheet(page)).ToBeHiddenAsync();
        var task = await _app.Task(id);
        Assert.Equal("Todo 2026-12-22 ", $"{task["status"]} {task["dueDate"]} {task["dateHint"]}");

        await Tab(page, "今天").ClickAsync();
        await Row(page, id).ClickAsync();
        await page.GetByLabel("期限").FillAsync("");
        await Sheet(page).GetByLabel("狀態").SelectOptionAsync("Someday");
        await Save(page).ClickAsync();
        await Expect(Sheet(page)).ToBeHiddenAsync();
        Assert.Equal("Someday ", $"{(await _app.Task(id))["status"]} {(await _app.Task(id))["dueDate"]}");
    }

    [Fact]
    public async Task 已寫入但沒收到回應時_保留輸入且再按一次不會重複新增()
    {
        var page = await Login();
        var lost = false;
        await page.RouteAsync("**/api/tasks", async route =>
        {
            if (route.Request.Method != "POST" || lost)
            {
                await route.ContinueAsync();
                return;
            }
            lost = true;
            await Reach(route);
            await route.AbortAsync();
        });
        await Button(page, "新增").ClickAsync();
        await Sheet(page).GetByLabel("標題").FillAsync("買票");
        await Save(page).ClickAsync();
        await Expect(Sheet(page).GetByRole(AriaRole.Alert)).ToContainTextAsync("連不到服務");
        await Expect(Sheet(page).GetByLabel("標題")).ToHaveValueAsync("買票");
        await Save(page).ClickAsync();
        await Expect(Sheet(page)).ToBeHiddenAsync();
        Assert.Equal(1, (int)(await _app.Get("/api/tasks"))["total"]!);
    }

    [Fact]
    public async Task 新增成功後可再新增一筆內容相同的待辦_並提示可能重複()
    {
        var page = await Login();
        foreach (var expected in new[] { "已新增", "已新增，可能和 #1 重複" })
        {
            await Button(page, "新增").ClickAsync();
            await Sheet(page).GetByLabel("標題").FillAsync("買票");
            await Save(page).ClickAsync();
            await Expect(page.GetByRole(AriaRole.Status)).ToHaveTextAsync(expected);
        }
        Assert.Equal(2, (int)(await _app.Get("/api/tasks"))["total"]!);
    }

    [Fact]
    public async Task 欄位已存但狀態未存時_再按一次只補送狀態()
    {
        var id = await _app.Add("會議", new { dueDate = "2026-12-22" });
        var page = await Login();
        await page.RouteAsync("**/status", route => route.AbortAsync(), new() { Times = 1 });
        await Row(page, id).ClickAsync();
        await Sheet(page).GetByLabel("標題").FillAsync("週會");
        await Sheet(page).GetByLabel("狀態").SelectOptionAsync("Waiting");
        await Save(page).ClickAsync();
        await Expect(Sheet(page).GetByRole(AriaRole.Alert)).ToContainTextAsync("連不到服務");
        await Save(page).ClickAsync();
        await Expect(Sheet(page)).ToBeHiddenAsync();
        Assert.Equal("週會 Waiting 3", $"{(await _app.Task(id))["title"]} {(await _app.Task(id))["status"]} {(await _app.Task(id))["version"]}");
    }

    [Fact]
    public async Task 完成後可復原到原本狀態()
    {
        var id = await _app.Add("進行中", new { status = "InProgress" });
        var page = await Login();
        await Button(page, "完成「進行中」").ClickAsync();
        await Shows(page, []);
        Assert.Equal("Done", (string?)(await _app.Task(id))["status"]);
        await Button(page, "復原").ClickAsync();
        await Shows(page, [id]);
        Assert.Equal("InProgress", (string?)(await _app.Task(id))["status"]);
    }

    [Fact]
    public async Task 清單過時時按完成不會覆蓋_而是更新清單()
    {
        var id = await _app.Add("報價單", new { dueDate = "2026-12-22" });
        var page = await Login();
        await Expect(Row(page, id)).ToBeVisibleAsync();
        await _app.Patch(id, 1, new { title = "報價單（延後）" });
        await Button(page, "完成「報價單」").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync("剛被改過");
        await Expect(Row(page, id)).ToContainTextAsync("報價單（延後）");
        Assert.Equal("Inbox", (string?)(await _app.Task(id))["status"]);
    }

    [Fact]
    public async Task 只標示別人一天內的異動_變更紀錄列出前後內容()
    {
        var mine = await _app.Create("我的", new { dueDate = "2026-12-22" }, http: _app.As(TestApp.Phone));
        var id = await _app.Add("AI 改過", new { dueDate = "2026-12-20" });
        _app.Clock.Now += TimeSpan.FromMinutes(5);
        await _app.Patch(id, 1, new { dueDate = "2026-12-22" });
        _app.Clock.Now += TimeSpan.FromMinutes(10);
        var page = await Login();
        await Expect(Row(page, id)).ToContainTextAsync("ChatGPT 10 分鐘前修改");
        await Expect(Row(page, (int)mine["task"]!["id"]!).Locator(".ai")).ToHaveCountAsync(0);

        await Row(page, id).ClickAsync();
        await Expect(Sheet(page).Locator(".history li")).ToHaveTextAsync([new Regex("ChatGPT.*期限.*12/20.*→.*12/22"), new Regex("ChatGPT.*新增")]);
    }

    [Fact]
    public async Task 有未儲存的修改時不會直接關閉()
    {
        var id = await _app.Add("會議", new { dueDate = "2026-12-22" });
        var page = await Login();
        await Row(page, id).ClickAsync();
        await Sheet(page).GetByLabel("標題").FillAsync("週會");
        await Button(page, "關閉").ClickAsync();
        await Expect(Sheet(page).GetByRole(AriaRole.Alert)).ToContainTextAsync("修改還沒儲存");
        await Button(page, "放棄修改").ClickAsync();
        await Expect(Sheet(page)).ToBeHiddenAsync();
        await Row(page, id).ClickAsync();
        await Expect(Sheet(page).GetByLabel("標題")).ToHaveValueAsync("會議");
        await Button(page, "關閉").ClickAsync();
        await Expect(Sheet(page)).ToBeHiddenAsync();
    }

    [Fact]
    public async Task 唯讀_token_可瀏覽_儲存時說明沒有權限()
    {
        var id = await _app.Add("會議", new { dueDate = "2026-12-22" });
        var page = await Login(client: TestApp.Viewer);
        await Row(page, id).ClickAsync();
        await Sheet(page).GetByLabel("標題").FillAsync("週會");
        await Save(page).ClickAsync();
        await Expect(Sheet(page).GetByRole(AriaRole.Alert)).ToContainTextAsync("只有讀取權限");
    }

    [Fact]
    public async Task 載入時連不到服務會說明並可重試()
    {
        await _app.Add("會議", new { dueDate = "2026-12-22" });
        var page = await Login();
        await page.Context.SetOfflineAsync(true);
        await Tab(page, "逾期").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync("連不到服務");
        await page.Context.SetOfflineAsync(false);
        await Button(page, "重試").ClickAsync();
        await Tab(page, "今天").ClickAsync();
        await Shows(page, [1]);

        // 開啟時就失敗，沒有任何內容可看，重試必須一直留著。
        await page.RouteAsync("**/api/**", route => route.AbortAsync());
        await page.ReloadAsync();
        await Expect(Button(page, "重試")).ToBeVisibleAsync();
        await page.WaitForTimeoutAsync(7500);
        await page.UnrouteAllAsync();
        await Button(page, "重試").ClickAsync();
        await Shows(page, [1]);
    }

    [Fact]
    public async Task 儲存途中不可關閉或繼續輸入_完成後才能編輯下一筆()
    {
        var id = await _app.Add("甲", new { dueDate = "2026-12-22" });
        var page = await Login();
        var release = await Hold(page, "**/api/tasks/*", "PATCH");
        await Row(page, id).ClickAsync();
        await Sheet(page).GetByLabel("標題").FillAsync("甲改");
        await Save(page).ClickAsync();
        await Expect(Save(page)).ToHaveTextAsync("儲存中…");
        Assert.True(await page.Locator("#sheet .fields").EvaluateAsync<bool>("f => f.inert"));
        await Sheet(page).GetByText("關閉").ClickAsync();
        await page.Keyboard.PressAsync("Escape");
        await Expect(Sheet(page)).ToBeVisibleAsync();
        release();
        await Expect(Sheet(page)).ToBeHiddenAsync();
        Assert.Equal("甲改", (string?)(await _app.Task(id))["title"]);
    }

    [Fact]
    public async Task 較慢開啟的待辦不會蓋掉正在輸入的新增畫面()
    {
        var id = await _app.Add("舊事", new { dueDate = "2026-12-22" });
        var page = await Login();
        var release = await Hold(page, $"**/api/tasks/{id}");
        await Row(page, id).ClickAsync();
        await Button(page, "新增").ClickAsync();
        await Sheet(page).GetByLabel("標題").FillAsync("打到一半");
        var late = page.WaitForResponseAsync($"**/api/tasks/{id}");
        release();
        await late;
        await page.WaitForTimeoutAsync(200);
        await Expect(Sheet(page).GetByLabel("標題")).ToHaveValueAsync("打到一半");
    }

    [Fact]
    public async Task 較慢的舊清單不會蓋掉新清單()
    {
        var id = await _app.Add("舊標題", new { dueDate = "2026-12-01" });
        var page = await Login();
        var fulfil = new TaskCompletionSource();
        var held = false;
        await page.RouteAsync("**/api/summary", async route =>
        {
            var response = await Reach(route);
            if (!held)
            {
                held = true;
                await fulfil.Task;
            }
            await route.FulfillAsync(new() { Response = response });
        });
        var first = page.WaitForRequestAsync("**/api/summary");
        await Tab(page, "逾期").ClickAsync();
        await first;
        await page.WaitForTimeoutAsync(200); // 讓第一次讀取先取得舊內容
        await _app.Patch(id, 1, new { title = "新標題" });
        // 只觸發一次更新，否則更晚完成的更新會掩蓋被舊內容覆蓋的瞬間
        await page.EvaluateAsync("document.dispatchEvent(new Event('visibilitychange'))");
        await Expect(Row(page, id)).ToContainTextAsync("新標題");
        var late = page.WaitForResponseAsync("**/api/summary");
        fulfil.SetResult();
        Assert.Contains("舊標題", await (await late).TextAsync());
        await page.WaitForTimeoutAsync(300);
        await Expect(Row(page, id)).ToContainTextAsync("新標題");
    }

    [Fact]
    public async Task 放棄沒收到回應的新增後_之後新增相同內容仍會建立()
    {
        var page = await Login();
        await page.RouteAsync("**/api/tasks", async route => { await Reach(route); await route.AbortAsync(); }, new() { Times = 1 });
        await Button(page, "新增").ClickAsync();
        await Sheet(page).GetByLabel("標題").FillAsync("買牛奶");
        await Save(page).ClickAsync();
        await Expect(Sheet(page).GetByRole(AriaRole.Alert)).ToContainTextAsync("連不到服務");
        await Button(page, "關閉").ClickAsync();
        await Button(page, "放棄修改").ClickAsync();

        await Button(page, "新增").ClickAsync();
        await Sheet(page).GetByLabel("標題").FillAsync("買牛奶");
        await Save(page).ClickAsync();
        await Expect(Sheet(page)).ToBeHiddenAsync();
        Assert.Equal(2, (int)(await _app.Get("/api/tasks"))["total"]!);
    }

    [Fact]
    public async Task 完成時停用的提醒在復原後不會恢復_須告知()
    {
        var id = await _app.Add("看診", new { dueDate = "2026-12-22" });
        _app.Execute($"INSERT INTO Reminders (TaskId, RemindAtUtc, Status, Version, CreatedAtUtc, UpdatedAtUtc) VALUES ({id}, '2026-12-23T00:00:00Z', 'Pending', 1, '2026-12-22T01:00:00Z', '2026-12-22T01:00:00Z')");
        var page = await Login();
        await Button(page, "完成「看診」").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync("已完成「看診」，1 個提醒已停用");
        await Button(page, "復原").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync("提醒不會恢復");
    }

    [Fact]
    public async Task 提示未儲存後繼續輸入_再次關閉仍會提示_衝突畫面也一樣()
    {
        var id = await _app.Add("會議", new { dueDate = "2026-12-22" });
        var page = await Login();
        await Row(page, id).ClickAsync();
        await Sheet(page).GetByLabel("標題").FillAsync("週會");
        await Button(page, "關閉").ClickAsync();
        await Sheet(page).GetByLabel("備註").FillAsync("補充");
        await Expect(Button(page, "放棄修改")).ToBeHiddenAsync();
        await Button(page, "關閉").ClickAsync();
        await Expect(Button(page, "放棄修改")).ToBeVisibleAsync();

        await _app.Patch(id, 1, new { project = "工作" });
        await Save(page).ClickAsync();
        await Expect(Button(page, "在最新內容上套用我的修改")).ToBeVisibleAsync();
        await Button(page, "關閉").ClickAsync();
        await Expect(Sheet(page).GetByRole(AriaRole.Alert)).ToContainTextAsync("再按一次關閉就會放棄");
        await Button(page, "關閉").ClickAsync();
        await Expect(Sheet(page)).ToBeHiddenAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(120)]
    [InlineData(250)]
    public async Task 連點圓圈只完成一筆(int delay)
    {
        foreach (var title in new[] { "甲", "乙", "丙" })
            await _app.Add(title, new { dueDate = "2026-12-22" });
        var page = await Login();
        var box = (await page.Locator(".done").First.BoundingBoxAsync())!;
        var (x, y) = (box.X + 20, box.Y + 25);
        await page.Mouse.ClickAsync(x, y);
        await page.WaitForTimeoutAsync(delay);
        await page.Mouse.ClickAsync(x, y);
        await Shows(page, [2, 3]);
        await page.WaitForTimeoutAsync(700);
        Assert.Equal(1, (int)(await _app.Get("/api/tasks?status=Done"))["total"]!);
        await page.Mouse.ClickAsync(x, y); // 停頓後仍可完成下一筆
        await Shows(page, [3]);
    }

    [Fact]
    public async Task 套用修改時_AI_已完成該筆_說明狀態沒有套用()
    {
        var id = await _app.Add("報價單", new { dueDate = "2026-12-22" });
        var page = await Login();
        await Row(page, id).ClickAsync();
        await Sheet(page).GetByLabel("標題").FillAsync("報價單第二版");
        await Sheet(page).GetByLabel("狀態").SelectOptionAsync("Waiting");
        await _app.SetStatus(id, 1, "Done");
        await Save(page).ClickAsync();
        await Button(page, "在最新內容上套用我的修改").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync("狀態沒有套用，因為這筆已完成。其他修改已套用");
        await Expect(page.Locator("#sheet-title")).ToBeFocusedAsync();
        await Expect(Sheet(page).GetByLabel("標題")).ToHaveValueAsync("報價單第二版");
        await Expect(Sheet(page).GetByLabel("狀態")).ToHaveValueAsync("Done");
    }

    [Fact]
    public async Task 編輯途中更新失敗時_仍可按重試()
    {
        var id = await _app.Add("會議", new { dueDate = "2026-12-22" });
        var page = await Login();
        await Row(page, id).ClickAsync();
        await Expect(Sheet(page)).ToBeVisibleAsync();
        await page.RouteAsync("**/api/summary", route => route.AbortAsync(), new() { Times = 1 });
        await page.EvaluateAsync("document.dispatchEvent(new Event('visibilitychange'))");
        var retried = page.WaitForResponseAsync("**/api/summary");
        await Button(page, "重試").ClickAsync();
        Assert.True((await retried).Ok);
        await Expect(Sheet(page)).ToBeVisibleAsync();
    }

    [Fact]
    public async Task 不合理的輸入在送出前擋下()
    {
        var page = await Open();
        await page.GetByLabel("Token").FillAsync("ｔｏｋｅｎ");
        await Button(page, "登入").ClickAsync();
        Assert.True(await page.GetByLabel("Token").EvaluateAsync<bool>("i => i.validity.patternMismatch"));

        await page.GetByLabel("Token").FillAsync(TestApp.Phone.Token);
        await Button(page, "登入").ClickAsync();
        await Button(page, "新增").ClickAsync();
        await Sheet(page).GetByLabel("標題").FillAsync("   ");
        await Save(page).ClickAsync();
        Assert.Equal("請填寫標題。", await Sheet(page).GetByLabel("標題").EvaluateAsync<string>("i => i.validationMessage"));
        Assert.Equal("9999-12-31", await page.GetByLabel("期限").GetAttributeAsync("max"));
        Assert.Equal("9999-12-31", await page.GetByLabel("回顧日").GetAttributeAsync("max"));
    }

    [Fact]
    public async Task 注音組字期間不查詢_選字後才查詢()
    {
        var page = await Login();
        await Tab(page, "搜尋").ClickAsync();
        var queries = new List<string>();
        page.Request += (_, request) =>
        {
            if (new Uri(request.Url).Query is var query && Regex.IsMatch(query, "q=[^&]"))
                queries.Add(Uri.UnescapeDataString(query));
        };
        await page.GetByRole(AriaRole.Searchbox).FocusAsync();
        var cdp = await page.Context.NewCDPSessionAsync(page);
        await cdp.SendAsync("Input.imeSetComposition", new() { ["text"] = "ㄇㄞ", ["selectionStart"] = 2, ["selectionEnd"] = 2 });
        await page.WaitForTimeoutAsync(500);
        Assert.Empty(queries);
        var searched = page.WaitForRequestAsync(new Regex("q=[^&]"));
        await cdp.SendAsync("Input.insertText", new() { ["text"] = "買" });
        await searched;
        await page.WaitForTimeoutAsync(400);
        Assert.Contains("q=買", Assert.Single(queries));
    }

    [Fact]
    public async Task 只改狀態又無法套用時_不說其他修改已套用()
    {
        var id = await _app.Add("報價單", new { dueDate = "2026-12-22" });
        var page = await Login();
        await Row(page, id).ClickAsync();
        await Sheet(page).GetByLabel("狀態").SelectOptionAsync("Waiting");
        await _app.SetStatus(id, 1, "Done");
        await Save(page).ClickAsync();
        await Button(page, "在最新內容上套用我的修改").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Status)).ToHaveTextAsync("狀態沒有套用，因為這筆已完成。");
    }

    // 瀏覽器不允許連續兩次攔下返回鍵，第二次一定會關閉畫面。
    [Theory]
    [InlineData("成功")]
    [InlineData("衝突")]
    [InlineData("斷線")]
    public async Task 儲存途中連按返回鍵_仍會看到結果且不遺失修改(string outcome)
    {
        var id = await _app.Add("甲", new { dueDate = "2026-12-22" });
        var page = await Login();
        var release = new TaskCompletionSource();
        await page.RouteAsync("**/api/tasks/*", async route =>
        {
            if (route.Request.Method != "PATCH")
            {
                await route.ContinueAsync();
                return;
            }
            await release.Task;
            await (outcome == "斷線" ? route.AbortAsync() : route.ContinueAsync());
        });
        await Row(page, id).ClickAsync();
        await Sheet(page).GetByLabel("標題").FillAsync("甲改");
        if (outcome == "衝突")
            await _app.Patch(id, 1, new { project = "工作" });
        await Save(page).ClickAsync();
        for (var i = 0; i < 4; i++)
            await page.Keyboard.PressAsync("Escape");
        await page.WaitForTimeoutAsync(200);
        await Expect(Sheet(page)).ToBeVisibleAsync();
        release.SetResult();
        if (outcome == "成功")
        {
            await Expect(Sheet(page)).ToBeHiddenAsync();
            await page.WaitForTimeoutAsync(200);
            await Expect(Sheet(page)).ToBeHiddenAsync();
            Assert.Equal("甲改", (string?)(await _app.Task(id))["title"]);
            return;
        }
        await Expect(Sheet(page).GetByRole(AriaRole.Alert)).ToContainTextAsync(outcome == "衝突" ? "ChatGPT 在你編輯時改過這筆" : "連不到服務");
        await Expect(Sheet(page)).ToBeVisibleAsync();
    }

    // 以瀏覽器的時鐘控制 400 毫秒的保護時間。使用真實時間時，主機較慢就會超過而誤判失敗。
    [Theory]
    [InlineData(0)]
    [InlineData(200)]
    [InlineData(399)]
    public async Task 清單上移後片刻內的點擊不會誤完成下一筆(int delay)
    {
        foreach (var title in new[] { "甲", "乙", "丙" })
            await _app.Add(title, new { dueDate = "2026-12-22" });
        var page = await Login();
        await page.Clock.InstallAsync();
        await page.Clock.PauseAtAsync(DateTime.UtcNow.AddMinutes(1));
        var first = (await page.Locator(".done").Nth(0).BoundingBoxAsync())!;
        var second = (await page.Locator(".done").Nth(1).BoundingBoxAsync())!;
        await page.Mouse.ClickAsync(first.X + 20, first.Y + 25);
        await Shows(page, [2, 3]);
        await page.Clock.RunForAsync(delay);
        await page.Mouse.ClickAsync(second.X + 20, second.Y + 25);
        await page.WaitForTimeoutAsync(300);
        Assert.Equal("Done", (string?)(await _app.Task(1))["status"]);
        Assert.Equal("Inbox", (string?)(await _app.Task(3))["status"]);

        // 保護時間結束後恢復接受點擊
        await page.Clock.RunForAsync(400 - delay);
        await page.Mouse.ClickAsync(second.X + 20, second.Y + 25);
        await Shows(page, [2]);
        Assert.Equal("Done", (string?)(await _app.Task(3))["status"]);
    }

    [Fact]
    public async Task 鍵盤連續完成兩筆不會被當成連點()
    {
        await _app.Add("甲", new { dueDate = "2026-12-22" });
        await _app.Add("乙", new { dueDate = "2026-12-22" });
        var page = await Login();
        await Button(page, "完成「甲」").PressAsync("Enter");
        await Shows(page, [2]);
        await Button(page, "完成「乙」").PressAsync("Enter");
        await Shows(page, []);
    }

    [Fact]
    public async Task 提示未儲存後儲存失敗_再次關閉仍會先提示()
    {
        var id = await _app.Add("會議", new { dueDate = "2026-12-22" });
        var page = await Login();
        await page.RouteAsync("**/api/tasks/*", route => route.Request.Method == "PATCH" ? route.AbortAsync() : route.ContinueAsync());
        await Row(page, id).ClickAsync();
        await Sheet(page).GetByLabel("標題").FillAsync("週會");
        await Button(page, "關閉").ClickAsync();
        await Save(page).ClickAsync();
        await Expect(Sheet(page).GetByRole(AriaRole.Alert)).ToContainTextAsync("連不到服務");
        await Button(page, "關閉").ClickAsync();
        await Expect(Sheet(page).GetByRole(AriaRole.Alert)).ToContainTextAsync("修改還沒儲存");
    }

    [Fact]
    public async Task 成功回應的內容中斷時_再按一次不會重複新增()
    {
        var page = await Login();
        await page.RouteAsync("**/api/tasks", async route =>
        {
            await Reach(route);
            await route.FulfillAsync(new() { Status = 201, ContentType = "application/json", Body = "{\"task\":{" });
        }, new() { Times = 1 });
        await Button(page, "新增").ClickAsync();
        await Sheet(page).GetByLabel("標題").FillAsync("買票");
        await Save(page).ClickAsync();
        await Expect(Sheet(page).GetByRole(AriaRole.Alert)).ToContainTextAsync("沒收到完整的回應");
        await Save(page).ClickAsync();
        await Expect(Sheet(page)).ToBeHiddenAsync();
        Assert.Equal(1, (int)(await _app.Get("/api/tasks"))["total"]!);
    }
}
