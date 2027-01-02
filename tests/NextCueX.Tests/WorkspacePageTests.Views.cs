using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace NextCueX.Tests;

/// <summary>手機頁的獨立清單、搜尋分頁下的檢視與常用篩選。</summary>
public sealed partial class WorkspacePageTests
{
    static ILocator Chip(IPage page, string name) => page.Locator("#views a", new() { HasText = name });
    static ILocator Filter(IPage page) => page.Locator("#filter");
    static ILocator FilterStatus(IPage page) => Filter(page).GetByLabel("狀態");
    static ILocator Headings(IPage page) => page.Locator("#list h2");

    [Fact]
    public async Task 重疊的待辦同時列入逾期與待回顧_換頁不重複_完成後兩邊移除且已完成可查()
    {
        for (var i = 1; i <= 51; i++)
            await _app.Add($"待辦 {i}", new { dueDate = "2026-12-20", reviewDate = "2026-12-22" });
        var both = await _app.Add("等廠商", new { status = "Waiting", dueDate = "2026-12-21", reviewDate = "2026-12-22" });
        var page = await Login();
        foreach (var tab in new[] { "逾期", "待回顧" })
        {
            await Expect(Tab(page, tab).Locator("small")).ToHaveTextAsync("52");
            await Tab(page, tab).ClickAsync();
            await Shows(page, Enumerable.Range(1, 50));
            await Button(page, "再顯示 2 件").ClickAsync();
            await Shows(page, Enumerable.Range(1, 52));
        }
        Assert.Contains($"waiting:{both}", await _app.Summary());

        await Button(page, "完成「等廠商」").ClickAsync();
        await Shows(page, Enumerable.Range(1, 51));
        await Expect(Tab(page, "逾期").Locator("small")).ToHaveTextAsync("51");
        await Tab(page, "搜尋").ClickAsync();
        await Chip(page, "已完成").ClickAsync();
        await Shows(page, [both]);
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 摘要失敗時其他清單仍可使用與翻頁_今天說明讀不到()
    {
        for (var i = 1; i <= 51; i++)
            await _app.Add($"待辦 {i}", new { dueDate = "2026-12-21" });
        var today = await _app.Add("今天的事", new { dueDate = "2026-12-22" });
        var page = await Open();
        await page.RouteAsync("**/api/summary", route => route.AbortAsync());
        await page.GetByLabel("Token").FillAsync(TestApp.Phone.Token);
        await Button(page, "登入").ClickAsync();
        await Expect(page.Locator("#list")).ToContainTextAsync("讀不到今天的安排");
        await Expect(page.Locator("#top")).Not.ToContainTextAsync("今天沒有到期的事");
        await Expect(page.Locator("#top")).ToContainTextAsync("12 月 星期二");
        await Tab(page, "逾期").ClickAsync();
        await page.ReloadAsync(); // 直接開在其他清單時不必提示，也不會遮住底部的按鈕
        await Button(page, "再顯示 1 件").ClickAsync();
        await Shows(page, Enumerable.Range(1, 51));
        await Row(page, 1).ClickAsync(); // 編輯畫面也不依賴摘要
        await Expect(Sheet(page).GetByLabel("標題")).ToHaveValueAsync("待辦 1");
        await Button(page, "關閉").ClickAsync();

        await Tab(page, "今天").ClickAsync();
        await Expect(Button(page, "重試")).ToBeVisibleAsync(); // 確定這次讀取已失敗才恢復連線，太早恢復會直接讀到內容
        await page.UnrouteAllAsync(new() { Behavior = UnrouteBehavior.Wait });
        await Button(page, "再讀一次").ClickAsync();
        await Shows(page, [today]);
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 專案分組跨頁時合併同一專案_沒有專案的另成一組()
    {
        var none = await _app.Add("沒有專案");
        for (var i = 0; i < 49; i++)
            await _app.Add($"甲 {i}", new { project = "甲專案" });
        for (var i = 0; i < 3; i++)
            await _app.Add($"乙 {i}", new { project = "乙專案", status = "Someday" });
        var page = await Login(320);
        await Tab(page, "搜尋").ClickAsync();
        await Chip(page, "專案").ClickAsync();
        // 依 Unicode 順序，乙在甲之前。最後一組可能還有下一頁，不可當成總數
        await Expect(Headings(page)).ToHaveTextAsync(["乙專案3 件", "甲專案已顯示 47 件"]);
        await Button(page, "再顯示 3 件").ClickAsync();
        await Expect(Headings(page)).ToHaveTextAsync(["乙專案3 件", "甲專案49 件", "沒有專案1 件"]);
        await Shows(page, [.. Enumerable.Range(51, 3), .. Enumerable.Range(2, 49), none]);
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"), "整頁需要橫向捲動");
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 未來七天由週五涵蓋到下週四_只含未結束()
    {
        _app.Clock.Now = DateTimeOffset.Parse("2026-12-25T09:00:00+08:00");
        await _app.Add("昨天", new { dueDate = "2026-12-24" });
        var friday = await _app.Add("週五", new { dueDate = "2026-12-25" });
        var thursday = await _app.Add("下週四深夜", new { dueAt = "2026-12-31T23:59:59+08:00" });
        await _app.Add("下週五", new { dueAt = "2027-01-01T00:00:00+08:00" });
        await _app.Add("沒有期限");
        await _app.SetStatus(await _app.Add("已完成", new { dueDate = "2026-12-26" }), 1, "Done");
        var waiting = await _app.Add("等待", new { dueDate = "2026-12-28", status = "Waiting" });
        var page = await Login();
        await Tab(page, "搜尋").ClickAsync();
        await Chip(page, "未來七天").ClickAsync();
        await Shows(page, [friday, waiting, thursday]);
        await Expect(Headings(page)).ToHaveTextAsync(["12/25（五）至 12/31（四）3 件"]);

        // 停在頁面上跨日後，以服務的今天重新計算
        _app.Clock.Now = DateTimeOffset.Parse("2026-12-26T00:00:00+08:00");
        await Return(page);
        await Shows(page, [waiting, thursday, 4]);
    }

    [Fact]
    public async Task 狀態檢視只列該狀態_返回鍵與重新整理停在原檢視()
    {
        var waiting = await _app.Add("等待", new { status = "Waiting" });
        var progress = await _app.Add("進行", new { status = "InProgress", dueDate = "2027-02-01" });
        var done = await _app.Add("做完");
        await _app.SetStatus(done, 1, "Done");
        await _app.SetStatus(await _app.Add("取消"), 1, "Cancelled");
        var page = await Login(320);
        await Tab(page, "搜尋").ClickAsync();
        Assert.True(await page.Locator("#views").EvaluateAsync<bool>("v => v.scrollWidth <= v.clientWidth"), "最窄的手機看不到全部檢視");
        foreach (var (name, id) in new[] { ("等待中", waiting), ("進行中", progress), ("已完成", done) })
        {
            await Chip(page, name).ClickAsync();
            await Shows(page, [id]);
            await Expect(Chip(page, name)).ToHaveAttributeAsync("aria-current", "page");
            await Expect(page.Locator("#views [aria-current]")).ToHaveCountAsync(1);
            await Expect(Chip(page, name)).ToBeInViewportAsync();
            await Expect(Tab(page, "搜尋")).ToHaveAttributeAsync("aria-current", "page");
            await Expect(Filter(page)).ToBeHiddenAsync();
        }
        await page.ReloadAsync();
        await Shows(page, [done]);
        await page.GoBackAsync();
        await Shows(page, [progress]);
        await Tab(page, "今天").ClickAsync();
        await Expect(page.Locator("#views")).ToBeHiddenAsync();
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 較慢的檢視回應不會顯示在另一個檢視()
    {
        var waiting = await _app.Add("等待", new { status = "Waiting" });
        var progress = await _app.Add("進行", new { status = "InProgress" });
        var page = await Login();
        await Tab(page, "搜尋").ClickAsync();
        await Shows(page, [waiting, progress]);
        var release = await Hold(page, "**/api/tasks?status=Waiting*");
        await Chip(page, "等待中").ClickAsync();
        await Shows(page, []); // 不可先顯示上一個檢視的內容
        await Chip(page, "進行中").ClickAsync();
        await Shows(page, [progress]);
        release();
        await page.WaitForTimeoutAsync(300);
        await Shows(page, [progress]);
    }

    /// <summary>以目前條件儲存一個常用篩選。</summary>
    static async Task SaveFilter(IPage page, string name)
    {
        var form = Filter(page).Locator("details");
        if (await form.GetAttributeAsync("open") is null)
            await form.Locator("summary").ClickAsync();
        await form.GetByLabel("名稱").FillAsync(name);
        await form.GetByRole(AriaRole.Button, new() { Name = "儲存" }).ClickAsync();
    }

    [Fact]
    public async Task 常用篩選可儲存套用與刪除_套用後由第一頁查詢全部資料_登出時清除()
    {
        for (var i = 1; i <= 51; i++)
            await _app.Add($"報價 {i}", new { project = "裝潢", status = "Waiting" });
        await _app.Add("報價 別的專案", new { project = "裝潢二期", status = "Waiting" });
        await _app.Add("報價 進行中", new { project = "裝潢", status = "InProgress" });
        var page = await Login(320);
        await Tab(page, "搜尋").ClickAsync();
        await page.GetByRole(AriaRole.Searchbox).FillAsync("報價");
        await Filter(page).GetByLabel("專案", new() { Exact = true }).FillAsync("裝潢");
        await FilterStatus(page).SelectOptionAsync("等待中");
        await Expect(Headings(page)).ToHaveTextAsync(["符合「報價」．裝潢．等待中51 件"]);
        await SaveFilter(page, "等報價");
        await Button(page, "再顯示 1 件").ClickAsync();
        await Shows(page, Enumerable.Range(1, 51));

        await page.ReloadAsync();
        await Expect(Headings(page)).ToHaveTextAsync(["所有未完成53 件"]);
        await Button(page, "再顯示 3 件").ClickAsync();
        await Button(page, "等報價").ClickAsync();
        await Shows(page, Enumerable.Range(1, 50)); // 回到第一頁
        await Expect(page.GetByRole(AriaRole.Searchbox)).ToHaveValueAsync("報價");
        await Expect(Filter(page).GetByLabel("專案", new() { Exact = true })).ToHaveValueAsync("裝潢");
        Assert.Equal("""[{"name":"等報價","q":"報價","project":"裝潢","status":"Waiting"}]""", await page.EvaluateAsync<string>("localStorage.getItem('filters')"));
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"), "整頁需要橫向捲動");

        await FilterStatus(page).SelectOptionAsync("進行中");
        await SaveFilter(page, "等報價"); // 同名時更新
        await Expect(Filter(page).Locator("#saved li")).ToHaveCountAsync(1);
        await SaveFilter(page, "第二個");
        await Button(page, "刪除常用篩選「等報價」").ClickAsync();
        await Expect(Filter(page).Locator("#saved li")).ToHaveCountAsync(1);
        await Button(page, "復原").ClickAsync();
        await Expect(Filter(page).Locator("#saved li")).ToHaveCountAsync(2);
        await Button(page, "刪除常用篩選「第二個」").ClickAsync();
        await Filter(page).Locator("summary").ClickAsync();
        await Filter(page).GetByLabel("名稱").FillAsync("打到一半");

        await _app.Remove("phone");
        await Return(page);
        await Expect(page.GetByLabel("Token")).ToBeVisibleAsync();
        Assert.Null(await page.EvaluateAsync<string?>("localStorage.getItem('filters')"));
        await Expect(Button(page, "復原")).ToHaveCountAsync(0); // 不可把前一個帳號的條件寫回來
        await page.GetByLabel("Token").FillAsync(TestApp.Viewer.Token);
        await Button(page, "登入").ClickAsync();
        await Expect(Filter(page).Locator("#saved li")).ToHaveCountAsync(0);
        await Expect(page.GetByRole(AriaRole.Searchbox)).ToHaveValueAsync("");
        await Expect(page.Locator("#filter-name")).ToHaveValueAsync("");
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 無法儲存常用篩選時說明_條件仍可使用()
    {
        var waiting = await _app.Add("等待", new { status = "Waiting" });
        await _app.Add("別的");
        var page = await Login();
        await page.EvaluateAsync("() => { Storage.prototype.setItem = () => { throw new DOMException('full', 'QuotaExceededError'); }; }");
        await Tab(page, "搜尋").ClickAsync();
        await FilterStatus(page).SelectOptionAsync("等待中");
        await Shows(page, [waiting]);
        await SaveFilter(page, "等待");
        await Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync("無法儲存常用篩選");
        await Expect(Filter(page).Locator("#saved li")).ToHaveCountAsync(0);
        await FilterStatus(page).SelectOptionAsync("收件匣");
        await Shows(page, [2]);
    }
}
