using System.Net;
using Microsoft.Playwright;
using NextCueX.Core;
using NextCueX.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace NextCueX.Tests;

/// <summary>後台的系統總覽頁：異常置前、手動更新、部分失敗與離頁。</summary>
public sealed partial class AdminPageTests
{
    static ILocator Panel(IPage page, string name) => page.Locator("section", new() { Has = page.GetByRole(AriaRole.Heading, new() { Name = name, Exact = true }) });
    static ILocator Alerts(IPage page) => Panel(page, "需要處理").GetByRole(AriaRole.Listitem);

    /// <summary>登入並開啟總覽，等到系統資訊出現。</summary>
    async Task<IPage> OpenOverview(int width = 1280)
    {
        var page = await Login(width);
        await Link(page, "總覽").ClickAsync();
        await Expect(page.Locator(".totals")).ToBeVisibleAsync();
        return page;
    }

    [Theory]
    [InlineData(320)]
    [InlineData(1280)]
    public async Task 總覽列出系統_通知_儲存與操作_沒有異常時明確說明(int width)
    {
        (await _app.BackedUp()).Create("manual");
        await _app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        await _app.Schedule(evening: new() { Enabled = true, Days = Enum.GetValues<DayOfWeek>(), Time = new(21, 0), WeekendTime = new(21, 0), SkipEmpty = false });
        await _app.Add("機密標題");
        _app.Clock.Now = _app.Clock.Now.AddMinutes(125);
        var page = await OpenOverview(width);
        await Expect(Panel(page, "需要處理")).ToContainTextAsync("沒有需要處理的項目");
        await Expect(page.Locator("main")).ToContainTextAsync("觀測於 12/22 11:05");
        var system = Panel(page, "系統");
        await Expect(system).ToContainTextAsync(new System.Text.RegularExpressions.Regex(@"版本\d+\.\d+\.\d+"));
        await Expect(system).ToContainTextAsync("啟動時間2026/12/22 09:00:00");
        await Expect(system).ToContainTextAsync("已運行2 小時 5 分鐘");
        await Expect(system).ToContainTextAsync("後台憑證到期2027/12/22 09:00:00");
        var notifications = Panel(page, "手機通知");
        await Expect(notifications).ToContainTextAsync("狀態啟用中");
        await Expect(notifications).ToContainTextAsync("待送提醒0 筆");
        await Expect(notifications).ToContainTextAsync("最近一次 ntfy 接受沒有紀錄");
        await Expect(notifications).ToContainTextAsync("下次早報未開啟");
        await Expect(notifications).ToContainTextAsync("下次晚間回顧12/22 21:00（週二）");
        await Expect(notifications).ToContainTextAsync("不代表手機已收到");
        var storage = Panel(page, "資料與備份");
        await Expect(storage).ToContainTextAsync(new System.Text.RegularExpressions.Regex("資料庫主檔[\\d.]+ (KB|MB)（不含 WAL）"));
        await Expect(storage).ToContainTextAsync("待辦1 筆");
        await Expect(storage).ToContainTextAsync("歷程1 筆");
        await Expect(storage).ToContainTextAsync("投遞0 筆");
        await Expect(storage).ToContainTextAsync("本機備份2 份");
        await Expect(storage).ToContainTextAsync("最近成功備份12/22 09:00");
        await Expect(storage).ToContainTextAsync("最近異機複製沒有紀錄");
        await Expect(page.Locator(".entry")).ToHaveCountAsync(5);
        await FitsWidth(page);
        Assert.DoesNotContain("機密", await page.Locator("main").InnerTextAsync());
        Assert.Empty(_errors);
    }

    [Theory]
    [InlineData(320)]
    [InlineData(1280)]
    public async Task 總覽將異常排在最前_附上查核方向(int width)
    {
        await _app.BackedUp();
        await _app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        await _app.Send(HttpMethod.Post, "/api/reminders", new { requestId = "r1", taskId = await _app.Add("備份"), remindAt = "2026-12-25T10:00:00+08:00" }, HttpStatusCode.Created);
        _app.Certify(DateTimeOffset.Parse("2026-12-25T10:03:00+08:00").AddDays(30));
        _app.Restart();
        _app.Ntfy.Down = true;
        foreach (var time in new[] { "10:00", "10:01", "10:03" })
        {
            _app.Clock.Now = DateTimeOffset.Parse($"2026-12-25T{time}:00+08:00");
            await _app.Dispatch();
        }
        var page = await OpenOverview(width);
        await Expect(Alerts(page)).ToHaveTextAsync([
            new System.Text.RegularExpressions.Regex("超過 48 小時沒有成功的備份.*服務日誌"), new("手機通知連續失敗.*投遞診斷"), new("後台憑證將在 30 天內到期.*重新啟動")]);
        Assert.Equal("需要處理", await page.Locator("main h2").First.InnerTextAsync());
        await Expect(Panel(page, "手機通知")).ToContainTextAsync("連續失敗1 筆");
        await FitsWidth(page);
        await Alerts(page).Nth(1).GetByRole(AriaRole.Link, new() { Name = "投遞診斷" }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "投遞診斷", Level = 1 })).ToBeVisibleAsync();

        _app.Clock.Now = DateTimeOffset.Parse("2027-01-24T10:03:00+08:00");
        await page.ReloadAsync();
        await SubmitLogin(page);
        await Link(page, "總覽").ClickAsync();
        await Expect(Alerts(page).First).ToContainTextAsync("後台憑證已過期");
        await Expect(page.GetByText("將在 30 天內到期")).ToHaveCountAsync(0);
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 以鍵盤重新整理總覽_讀取中不重複送出_完成後焦點不變()
    {
        await _app.BackedUp();
        var page = await OpenOverview();
        var (release, requests) = (new TaskCompletionSource(), 0);
        await page.RouteAsync("**/admin/api/overview", async route => { requests++; await release.Task; await route.ContinueAsync(); });
        await _app.Add("新增的待辦");
        await _app.Manage(c => c.CreateAsync(new("r1", "新客戶端", ClientAuth.Bearer), default));
        _app.Clock.Now = _app.Clock.Now.AddMinutes(3);
        await Button(page, "重新整理").FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        await Expect(page.Locator("#top")).ToContainTextAsync("讀取中");
        await page.Keyboard.PressAsync("Enter");
        release.SetResult();
        await Expect(page.Locator("#top")).ToContainTextAsync("已更新");
        await Expect(Button(page, "重新整理")).ToBeFocusedAsync();
        await Expect(page.Locator("main")).ToContainTextAsync("觀測於 12/22 09:03");
        await Expect(Panel(page, "資料與備份")).ToContainTextAsync("待辦1 筆");
        await Expect(page.Locator(".totals")).ToHaveTextAsync("全部 Client5啟用中5已停用0可寫入3唯讀2");
        await Expect(page.Locator(".entry").First).ToContainTextAsync("新增「新客戶端」");
        Assert.Equal(1, requests);
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 系統資訊讀取失敗時仍顯示_Client_與操作_更新失敗時標明舊資料的時間()
    {
        await _app.BackedUp();
        var page = await Login();
        await page.RouteAsync("**/admin/api/overview", route => route.AbortAsync());
        await Link(page, "總覽").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Alert)).ToHaveTextAsync(["無法取得系統資訊，請重新整理再試。", ""]);
        await Expect(page.Locator(".totals")).ToBeVisibleAsync();
        await Expect(page.GetByText("沒有需要處理的項目")).ToHaveCountAsync(0); // 不可把讀取失敗當成正常

        await page.UnrouteAsync("**/admin/api/overview");
        await Button(page, "重新整理").ClickAsync();
        await Expect(Panel(page, "系統")).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Alert)).ToHaveTextAsync(["", ""]);

        _app.Clock.Now = _app.Clock.Now.AddMinutes(3);
        await page.Clock.SetFixedTimeAsync(_app.Clock.Now.UtcDateTime);
        foreach (var path in new[] { "**/admin/api/overview", "**/audit?*" })
            await page.RouteAsync(path, route => route.AbortAsync());
        await Button(page, "重新整理").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Alert)).ToHaveTextAsync([
            "系統資訊無法更新，以下是 2026/12/22 09:00:00 的資料，可能已經過期。", "Client 與操作紀錄無法更新，以下是 2026/12/22 09:00:00 的資料，可能已經過期。"]);
        await Expect(page.Locator("#top")).ToContainTextAsync("更新失敗");
        await Expect(Panel(page, "系統")).ToBeVisibleAsync();
        await Expect(page.Locator(".entry").First).ToBeVisibleAsync();
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 備份無法讀取且通知隔離時_標明無法取得與隔離_不顯示下次時間()
    {
        await _app.BackedUp();
        await _app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);
        await _app.Schedule(evening: new() { Enabled = true, Days = Enum.GetValues<DayOfWeek>(), Time = new(21, 0), WeekendTime = new(21, 0), SkipEmpty = false });
        _app.Settings = [.. _app.Settings, ("NextCueX:NotificationIsolation", "true")];
        _app.Restart();
        File.SetUnixFileMode(_app.Paths.Backups, UnixFileMode.None);
        try
        {
            var page = await OpenOverview();
            await Expect(Alerts(page)).ToHaveTextAsync([new System.Text.RegularExpressions.Regex("無法讀取備份目錄"), new("通知隔離中")]);
            await Expect(Panel(page, "資料與備份")).ToContainTextAsync("本機備份無法取得");
            await Expect(Panel(page, "資料與備份")).ToContainTextAsync("待辦0 筆");
            await Expect(Panel(page, "手機通知")).ToContainTextAsync("狀態隔離中");
            await Expect(Panel(page, "手機通知")).ToContainTextAsync("下次晚間回顧已暫停");
            await Expect(Panel(page, "手機通知")).Not.ToContainTextAsync("21:00");
        }
        finally
        {
            File.SetUnixFileMode(_app.Paths.Backups, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task 停用通知時標明已停用_不列為異常()
    {
        await _app.BackedUp();
        var page = await OpenOverview();
        await Expect(Panel(page, "手機通知")).ToContainTextAsync("狀態已停用");
        await Expect(Panel(page, "需要處理")).ToContainTextAsync("沒有需要處理的項目");
    }

    [Fact]
    public async Task 重新整理總覽途中離頁_較晚的回應不影響目前頁面()
    {
        var page = await OpenOverview();
        var release = new TaskCompletionSource();
        await page.RouteAsync("**/admin/api/overview", async route => { await release.Task; await route.ContinueAsync(); });
        await Button(page, "重新整理").ClickAsync();
        await Link(page, "帳號設定").ClickAsync();
        await Expect(page.GetByLabel("目前密碼")).ToBeVisibleAsync();
        await page.RunAndWaitForResponseAsync(() => { release.SetResult(); return Task.CompletedTask; }, "**/admin/api/overview");
        await page.EvaluateAsync("() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)))");
        await Expect(page.GetByLabel("目前密碼")).ToBeVisibleAsync();
        await Expect(Button(page, "重新整理")).ToHaveCountAsync(0);
        await Expect(page.Locator("#status")).ToHaveTextAsync("");
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 登入過期後切換到總覽_回到登入並停在密碼欄()
    {
        var page = await Login();
        _app.Clock.Now = _app.Clock.Now.AddMinutes(31);
        await Link(page, "總覽").ClickAsync();
        await Expect(page.Locator("#status")).ToContainTextAsync("登入已失效");
        await page.EvaluateAsync("() => new Promise(done => setTimeout(done, 200))"); // 換頁後的焦點移動不可蓋過密碼欄
        await Expect(page.GetByLabel("密碼", new() { Exact = true })).ToBeFocusedAsync();
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 重新整理總覽時登入已過期_清除內容並回到登入()
    {
        var page = await OpenOverview();
        _app.Clock.Now = _app.Clock.Now.AddMinutes(31);
        await Button(page, "重新整理").ClickAsync();
        await Expect(page.Locator("#status")).ToContainTextAsync("登入已失效");
        await Expect(page.GetByLabel("密碼", new() { Exact = true })).ToBeFocusedAsync();
        Assert.DoesNotContain("資料庫主檔", await page.ContentAsync());
        Assert.Empty(_errors);
    }
}
