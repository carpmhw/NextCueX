using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace NextCueX.Tests;

/// <summary>手機頁的提醒總覽、投遞紀錄與逐筆異動。</summary>
public sealed partial class WorkspacePageTests
{
    const string Unconfirmed = "提醒尚未確認";

    /// <summary>直接寫入多筆等待送出的提醒，由指定時刻起每分鐘一筆，用來產生超過一頁的資料。</summary>
    void Fill(int taskId, int count, string firstUtc, string status = "Pending") => _app.Execute($"""
        WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i + 1 < {count})
        INSERT INTO Reminders (TaskId, RemindAtUtc, Status, Version, CreatedAtUtc, UpdatedAtUtc)
        SELECT {taskId}, strftime('%Y-%m-%dT%H:%M:%SZ', '{firstUtc}', '+' || i || ' minutes'), '{status}', 1, '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z' FROM n
        """);

    /// <summary>收集讀取提醒的請求，用來核對共用查詢與停止取頁。</summary>
    static List<string> Watch(IPage page)
    {
        var queries = new List<string>();
        page.Request += (_, request) =>
        {
            if (new Uri(request.Url) is { AbsolutePath: "/api/reminders" } url && request.Method == "GET")
                queries.Add(url.Query);
        };
        return queries;
    }

    /// <summary>觸發一次重新整理，與從其他 App 切回來相同。</summary>
    static Task Return(IPage page) => page.EvaluateAsync("document.dispatchEvent(new Event('visibilitychange'))");

    static ILocator Next(IPage page, int id) => Row(page, id).Locator(".remind");
    static ILocator Dialog(IPage page) => page.Locator("#reminders");

    [Theory]
    [InlineData(320)]
    [InlineData(390)]
    public async Task 下次提醒跨頁查找_總覽依時間再依編號排列_原話不列入(int width)
    {
        var a = await _app.Add("甲", new { dueDate = "2026-12-22" });
        var b = await _app.Add("乙", new { dueDate = "2026-12-22" });
        var c = await _app.Add("丙", new { dueDate = "2026-12-22", remindHint = "明早八點提醒我" });
        Fill(b, 100, "2026-12-20T00:00:00Z"); // 已過時間但尚未送出，占滿第一頁
        Fill(b, 1, "2026-12-23T00:00:00Z");
        Fill(a, 1, "2026-12-23T00:00:00Z");
        Fill(a, 1, "2026-12-22T10:00:00Z");

        var page = await Open(width);
        var queries = Watch(page);
        await page.GetByLabel("Token").FillAsync(TestApp.Phone.Token);
        await Button(page, "登入").ClickAsync();
        await Expect(Next(page, a)).ToHaveTextAsync("提醒 今天 18:00");
        await Expect(Next(page, b)).ToHaveTextAsync("提醒 明天 08:00");
        await Expect(Next(page, c)).ToBeHiddenAsync();
        Assert.Equal(["?status=Pending&pageSize=100&page=1", "?status=Pending&pageSize=100&page=2"], queries);

        await Tab(page, "提醒").ClickAsync();
        await Shows(page, [103, 101, 102]);
        await Expect(page.Locator("#list .open")).ToHaveTextAsync([new Regex("甲.*今天 18:00"), new Regex("乙.*明天 08:00"), new Regex("甲.*明天 08:00")]);
        await Expect(page.Locator("#top")).ToContainTextAsync("台北時間");
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"), "總覽需要橫向捲動");
        await Row(page, 101).ClickAsync();
        await Expect(page.Locator("#sheet-title")).ToHaveTextAsync($"編輯 #{b}");
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 找齊清單的下次提醒後停止取頁_總覽可載入更多()
    {
        var shown = await _app.Add("今天的事", new { dueDate = "2026-12-22" });
        Fill(shown, 1, "2026-12-22T10:00:00Z");
        Fill(await _app.Add("別的事"), 120, "2026-12-23T00:00:00Z");
        var page = await Login();
        await Expect(Next(page, shown)).ToHaveTextAsync("提醒 今天 18:00");
        var queries = Watch(page);
        await page.RunAndWaitForResponseAsync(() => Tab(page, "提醒").ClickAsync(), "**/api/reminders?*");
        await Shows(page, Enumerable.Range(1, 100));
        await page.WaitForTimeoutAsync(200); // 沒有接著取下一頁
        Assert.Equal(["?status=Pending&pageSize=100&page=1"], queries);
        await Button(page, "載入更多提醒").ClickAsync();
        await Shows(page, Enumerable.Range(1, 121));
        await Expect(Button(page, "載入更多提醒")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task 遇到_429_停止取頁_未查到的標示尚未確認_再查時從中斷處繼續()
    {
        var first = await _app.Add("前面的", new { dueDate = "2026-12-22" });
        var last = await _app.Add("最後的", new { dueDate = "2026-12-22" });
        var none = await _app.Add("沒有提醒", new { dueDate = "2026-12-22" });
        Fill(first, 200, "2026-12-23T00:00:00Z");
        Fill(last, 1, "2026-12-25T00:00:00Z");
        var page = await Open();
        var queries = Watch(page);
        await page.RouteAsync("**/api/reminders?*page=2", route => route.FulfillAsync(new()
        {
            Status = 429, ContentType = "application/json", Body = """{"code":"RATE_LIMITED","message":"請求過於頻繁，請於一分鐘後再試。"}""",
        }), new() { Times = 1 });
        await page.GetByLabel("Token").FillAsync(TestApp.Phone.Token);
        await Button(page, "登入").ClickAsync();

        await Expect(page.Locator("#remind-error")).ToContainTextAsync("請求過於頻繁");
        await Expect(Next(page, first)).ToHaveTextAsync("提醒 明天 08:00");
        await Expect(Next(page, last)).ToHaveTextAsync(Unconfirmed);
        await Expect(Next(page, none)).ToHaveTextAsync(Unconfirmed);
        await page.WaitForTimeoutAsync(300);
        Assert.Equal(2, queries.Count);

        await Button(page, "再查一次提醒").ClickAsync();
        await Expect(Next(page, last)).ToHaveTextAsync("提醒 12/25（五） 08:00");
        await Expect(Next(page, none)).ToBeHiddenAsync();
        await Expect(page.Locator("#remind-error")).ToBeHiddenAsync();
        Assert.Equal(["2", "3"], queries.Skip(2).Select(q => q[^1..]));
    }

    [Fact]
    public async Task 提醒讀取失敗時仍可使用待辦_且不誤報沒有提醒()
    {
        var id = await _app.Add("看診", new { dueDate = "2026-12-22" });
        Fill(id, 1, "2026-12-22T10:00:00Z");
        var page = await Open();
        await page.RouteAsync("**/api/reminders?*", route => route.AbortAsync());
        await page.GetByLabel("Token").FillAsync(TestApp.Phone.Token);
        await Button(page, "登入").ClickAsync();
        await Expect(page.Locator("#remind-error")).ToContainTextAsync("連不到服務");
        await Expect(Next(page, id)).ToHaveTextAsync(Unconfirmed);

        await Tab(page, "提醒").ClickAsync();
        await Expect(page.Locator("#list")).ToContainTextAsync("還沒查完");
        await Expect(page.Locator("#list")).Not.ToContainTextAsync("沒有即將到來的提醒");
        await page.UnrouteAllAsync();
        await Button(page, "再查一次提醒").ClickAsync();
        await Shows(page, [1]);

        await _app.SetStatus(id, 1, "Done");
        await Return(page);
        await Expect(page.Locator("#list")).ToContainTextAsync("沒有即將到來的提醒");
    }

    [Fact]
    public async Task 登出後清空提醒_較慢的舊回應不會出現在下一個帳號()
    {
        var id = await _app.Add("看診", new { dueDate = "2026-12-22" });
        Fill(id, 1, "2026-12-22T10:00:00Z");
        var page = await Login();
        await Expect(Next(page, id)).ToHaveTextAsync("提醒 今天 18:00");

        var (old, fresh, reached) = (new TaskCompletionSource(), new TaskCompletionSource(), new TaskCompletionSource());
        await page.RouteAsync("**/api/reminders?*", async route =>
        {
            var first = !reached.Task.IsCompleted;
            var response = await Reach(route);
            reached.TrySetResult();
            await (first ? old : fresh).Task;
            await route.FulfillAsync(new() { Response = response });
        });
        await Return(page);
        await reached.Task;
        await _app.Remove("phone");
        await Return(page);
        await Expect(page.GetByLabel("Token")).ToBeVisibleAsync();

        await page.GetByLabel("Token").FillAsync(TestApp.Viewer.Token);
        await Button(page, "登入").ClickAsync();
        await Expect(Next(page, id)).ToHaveTextAsync(Unconfirmed);
        var late = page.WaitForResponseAsync("**/api/reminders?*");
        old.SetResult();
        await late;
        await page.WaitForTimeoutAsync(200);
        await Expect(Next(page, id)).ToHaveTextAsync(Unconfirmed);
        fresh.SetResult();
        await Expect(Next(page, id)).ToHaveTextAsync("提醒 今天 18:00");
    }

    /// <summary>啟用通知，改由假的 ntfy 接收。</summary>
    Task Enable() => _app.Configure(true, "http://ntfy", "todo", FakeNtfy.Token);

    /// <summary>經 REST 新增提醒並回傳編號。</summary>
    async Task<int> Remind(int taskId, string at) =>
        (int)(await _app.Send(HttpMethod.Post, "/api/reminders", new { requestId = TestApp.NewId(), taskId, remindAt = at }, HttpStatusCode.Created))["reminder"]!["id"]!;

    /// <summary>經 REST 改期或取消，代表其他客戶端的異動。</summary>
    Task Change(int id, int version, string? at = null) =>
        _app.Send(HttpMethod.Patch, $"/api/reminders/{id}", new { requestId = TestApp.NewId(), expectedVersion = version, remindAt = at, cancel = at is null ? true : (bool?)null });

    /// <summary>將時鐘設到指定時刻並執行一輪排程。</summary>
    Task At(string time)
    {
        _app.Clock.Now = DateTimeOffset.Parse(time);
        return _app.Dispatch();
    }

    /// <summary>重新讀取一筆待辦的提醒，格式為「編號 時間 狀態 版本」。</summary>
    async Task<string[]> Reminders(int taskId) =>
        [.. (await _app.Get($"/api/reminders?taskId={taskId}&pageSize=100"))["items"]!.AsArray().OrderBy(r => (int)r!["id"]!)
            .Select(r => $"{r!["id"]} {r["remindAt"]} {r["status"]} {r["version"]}")];

    /// <summary>從收件匣開啟待辦，再開啟它的提醒。</summary>
    static async Task OpenReminders(IPage page, int taskId)
    {
        await Tab(page, "收件匣").ClickAsync();
        await Row(page, taskId).ClickAsync();
        await Button(page, "提醒與投遞紀錄").ClickAsync();
        await Expect(Dialog(page)).ToBeVisibleAsync();
    }

    static ILocator Item(IPage page, int id) => Dialog(page).Locator($"[data-id='{id}']");
    static ILocator Act(ILocator scope, string name) => scope.GetByText(name, new() { Exact = true });

    [Fact]
    public async Task 提醒明細區分目前排程與歷次投遞結果()
    {
        await Enable();
        var id = await _app.Add("看診");
        var moved = await Remind(id, "2026-12-23T08:00:00+08:00");
        var unknown = await Remind(id, "2026-12-23T09:00:00+08:00");
        var missed = await Remind(id, "2026-12-23T09:30:00+08:00");
        var failing = await Remind(id, "2026-12-24T10:30:00+08:00");
        var cancelled = await Remind(id, "2026-12-26T08:00:00+08:00");
        await Change(cancelled, 1);
        await At("2026-12-23T08:00:00+08:00");
        await Change(moved, 1, "2026-12-25T08:00:00+08:00");
        _app.Ntfy.LoseResponse = true;
        await At("2026-12-23T09:00:00+08:00");
        _app.Ntfy.LoseResponse = false;
        await At("2026-12-24T10:00:00+08:00"); // 期間服務沒有執行，超過 24 小時者列為漏送，結果未知者停止重試
        _app.Ntfy.Down = true;
        await At("2026-12-24T10:30:00+08:00");

        var page = await Login(320);
        await OpenReminders(page, id);
        await Expect(Item(page, moved).Locator(".when")).ToHaveTextAsync(new Regex("12/25（五） 08:00.*等待送出"));
        await Expect(Item(page, moved).Locator(".deliveries li")).ToHaveTextAsync(["排定 12/23 08:00：已送出，試了 1 次"]);
        await Expect(Item(page, unknown).Locator(".when")).ToContainTextAsync("結果未知");
        await Expect(Item(page, unknown).Locator(".deliveries li")).ToHaveTextAsync([new Regex("^排定 12/23 09:00：結果未知，試了 1 次，.*已停止重試$")]);
        await Expect(Item(page, missed).Locator(".when")).ToContainTextAsync("漏送");
        await Expect(Item(page, missed).Locator(".deliveries li")).ToHaveTextAsync([new Regex("^漏送通知，排定 12/24 10:00：已送出")]);
        await Expect(Item(page, failing).Locator(".when")).ToContainTextAsync("還沒送出");
        await Expect(Item(page, failing).Locator(".deliveries li")).ToHaveTextAsync(["排定 12/24 10:30：還沒送出，試了 1 次，無法連線，下次嘗試 12/24 10:31"]);
        await Expect(Item(page, cancelled).Locator(".when")).ToContainTextAsync("已取消");
        await Expect(Item(page, cancelled).Locator(".deliveries li")).ToHaveCountAsync(0);
        await Expect(Dialog(page)).ToContainTextAsync("不代表手機已經顯示");
        await Expect(Dialog(page)).ToContainTextAsync("台北時間");
        Assert.True(await Dialog(page).EvaluateAsync<bool>("d => d.scrollWidth <= innerWidth"), "提醒畫面需要橫向捲動");
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 送出途中結束待辦_投遞紀錄標示沒有送出且停止重試()
    {
        await Enable();
        var id = await _app.Add("看診");
        var reminder = await Remind(id, "2026-12-23T08:00:00+08:00");
        (_app.Ntfy.Status, _app.Ntfy.During) = (HttpStatusCode.ServiceUnavailable, () => _app.SetStatus(id, 1, "Done"));
        await At("2026-12-23T08:00:00+08:00");
        var page = await Login();
        await Tab(page, "搜尋").ClickAsync();
        await FilterStatus(page).SelectOptionAsync("全部，含已結束");
        await Expect(Next(page, id)).ToBeHiddenAsync();
        await Row(page, id).ClickAsync();
        await Button(page, "提醒與投遞紀錄").ClickAsync();
        await Expect(Item(page, reminder).Locator(".when")).ToContainTextAsync("已取消");
        await Expect(Item(page, reminder).Locator(".deliveries li")).ToHaveTextAsync(["排定 12/23 08:00：沒有送出，試了 1 次，HTTP 503，已停止重試"]);
    }

    [Fact]
    public async Task 提醒超過一百筆時可載入其餘_不漏掉較晚的排程()
    {
        var id = await _app.Add("看診");
        Fill(id, 101, "2026-12-01T00:00:00Z", "Sent");
        Fill(id, 1, "2026-12-23T00:00:00Z");
        var page = await Login();
        await OpenReminders(page, id);
        await Expect(Dialog(page).Locator("[data-id]")).ToHaveCountAsync(100);
        await Button(page, "載入其餘 2 個較晚的提醒").ClickAsync();
        await Expect(Dialog(page).Locator("[data-id]")).ToHaveCountAsync(102);
        await Expect(Item(page, 102).Locator(".when")).ToContainTextAsync("等待送出");
    }

    [Fact]
    public async Task 查看提醒不影響編輯中的內容_總覽可直接開啟提醒()
    {
        var id = await _app.Add("看診");
        Fill(id, 1, "2026-12-23T00:00:00Z");
        var page = await Login();
        await Tab(page, "收件匣").ClickAsync();
        await Row(page, id).ClickAsync();
        await Sheet(page).GetByLabel("標題").FillAsync("看牙醫");
        await Button(page, "提醒與投遞紀錄").ClickAsync();
        await Expect(Item(page, 1)).ToBeVisibleAsync();
        await page.Keyboard.PressAsync("Escape");
        await Expect(Dialog(page)).ToBeHiddenAsync();
        await Expect(Sheet(page).GetByLabel("標題")).ToHaveValueAsync("看牙醫");
        await Button(page, "關閉").ClickAsync();
        await Button(page, "放棄修改").ClickAsync();

        await Tab(page, "提醒").ClickAsync();
        await Button(page, "調整「看診」的提醒").ClickAsync();
        await Expect(Item(page, 1)).ToBeVisibleAsync();
        await Act(Dialog(page), "關閉").ClickAsync();
        await Expect(Dialog(page)).ToBeHiddenAsync();
    }

    static ILocator Submit(IPage page) => Dialog(page).Locator("button[type=submit]");
    static ILocator Problem(IPage page) => Dialog(page).GetByRole(AriaRole.Alert);

    /// <summary>在提醒畫面填入日期與時間。</summary>
    static async Task Pick(IPage page, string date, string time)
    {
        await page.GetByLabel("提醒日期").FillAsync(date);
        await page.GetByLabel("提醒時間").FillAsync(time);
    }

    /// <summary>送達服務但丟棄第一次的回應，代表逾時或斷線。</summary>
    static Task Lose(IPage page, string url) => page.RouteAsync(url, async route => { await Reach(route); await route.AbortAsync(); }, new() { Times = 1 });

    [Fact]
    public async Task 同一筆待辦可新增多個提醒_卡片改為最早的一個_期限不變()
    {
        await Enable();
        var id = await _app.Add("看診", new { dueDate = "2026-12-26" });
        var page = await Login(320);
        await OpenReminders(page, id);
        await Expect(Dialog(page)).ToContainTextAsync("還沒有設定提醒");
        foreach (var (date, time) in new[] { ("2026-12-23", "08:00"), ("2026-12-22", "18:00") })
        {
            await Button(page, "新增提醒").ClickAsync();
            await Pick(page, date, time);
            await Submit(page).ClickAsync();
            await Expect(Button(page, "新增提醒")).ToBeVisibleAsync();
        }
        await Expect(Dialog(page).Locator(".when")).ToHaveTextAsync([new Regex("12/22（二） 18:00"), new Regex("12/23（三） 08:00")]);
        Assert.Equal(["1 2026-12-23T08:00:00+08:00 Pending 1", "2 2026-12-22T18:00:00+08:00 Pending 1"], await Reminders(id));
        Assert.Equal("2026-12-26 1", $"{(await _app.Task(id))["dueDate"]} {(await _app.Task(id))["version"]}");
        await Act(Dialog(page), "關閉").ClickAsync();
        await Button(page, "關閉").ClickAsync();
        await Expect(Next(page, id)).ToHaveTextAsync("提醒 今天 18:00");
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 改期只影響選取的那一個_不連動待辦期限()
    {
        await Enable();
        var id = await _app.Add("看診", new { dueDate = "2026-12-26" });
        await Remind(id, "2026-12-23T08:00:00+08:00");
        await Remind(id, "2026-12-24T08:00:00+08:00");
        var page = await Login();
        await OpenReminders(page, id);
        await Act(Item(page, 1), "改期").ClickAsync();
        await Expect(page.GetByLabel("提醒日期")).ToHaveValueAsync("2026-12-23");
        await Expect(page.GetByLabel("提醒時間")).ToHaveValueAsync("08:00");
        await Pick(page, "2026-12-25", "07:30");
        await Submit(page).ClickAsync();
        await Expect(Item(page, 1).Locator(".when")).ToContainTextAsync("12/25（五） 07:30");
        Assert.Equal(["1 2026-12-25T07:30:00+08:00 Pending 2", "2 2026-12-24T08:00:00+08:00 Pending 1"], await Reminders(id));
        Assert.Equal("2026-12-26 1", $"{(await _app.Task(id))["dueDate"]} {(await _app.Task(id))["version"]}");
    }

    [Fact]
    public async Task 稍後提醒先顯示目標時間_並沿用原編號_取消只影響一筆()
    {
        await Enable();
        var id = await _app.Add("看診");
        await Remind(id, "2026-12-23T08:00:00+08:00");
        await Remind(id, "2026-12-23T12:00:00+08:00");
        await Remind(id, "2026-12-23T15:00:00+08:00");
        await At("2026-12-23T08:10:00+08:00");
        var page = await Login();
        await OpenReminders(page, id);

        // 已送出的以現在起算
        await Act(Item(page, 1), "稍後提醒").ClickAsync();
        await Expect(Item(page, 1)).ToContainTextAsync("改到 12/23（三） 09:10 再提醒");
        Assert.Equal("1 2026-12-23T08:00:00+08:00 Sent 1", (await Reminders(id))[0]);
        await Submit(page).ClickAsync();
        await Expect(Item(page, 1).Locator(".when")).ToContainTextAsync("12/23（三） 09:10等待送出");

        // 還沒到的以原時間起算
        await Act(Item(page, 2), "稍後提醒").ClickAsync();
        await Expect(Item(page, 2)).ToContainTextAsync("改到 12/23（三） 13:00 再提醒");
        await Submit(page).ClickAsync();
        await Expect(Item(page, 2).Locator(".when")).ToContainTextAsync("13:00");

        await Act(Item(page, 3), "取消提醒").ClickAsync();
        await Expect(Item(page, 3)).ToContainTextAsync("無法收回");
        await Act(Item(page, 3), "返回").ClickAsync();
        Assert.Equal("3 2026-12-23T15:00:00+08:00 Pending 1", (await Reminders(id))[2]);
        await Act(Item(page, 3), "取消提醒").ClickAsync();
        await Submit(page).ClickAsync();
        await Expect(Item(page, 3).Locator(".when")).ToContainTextAsync("已取消");
        await Expect(Act(Item(page, 3), "取消提醒")).ToHaveCountAsync(0);
        Assert.Equal(["1 2026-12-23T09:10:00+08:00 Pending 2", "2 2026-12-23T13:00:00+08:00 Pending 2", "3 2026-12-23T15:00:00+08:00 Cancelled 2"], await Reminders(id));
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 沒收到回應時再按一次_沿用原時間且不重複_另外新增相同時間仍會建立()
    {
        await Enable();
        var id = await _app.Add("看診");
        var page = await Login();
        await OpenReminders(page, id);
        await Lose(page, "**/api/reminders");
        await Button(page, "新增提醒").ClickAsync();
        await Pick(page, "2026-12-22", "12:00");
        await Submit(page).ClickAsync();
        await Expect(Problem(page)).ToContainTextAsync("連不到服務");
        await Expect(page.GetByLabel("提醒時間")).ToHaveValueAsync("12:00");
        await Submit(page).ClickAsync();
        await Expect(Item(page, 1)).ToBeVisibleAsync();
        Assert.Equal(["1 2026-12-22T12:00:00+08:00 Pending 1"], await Reminders(id));

        await Lose(page, "**/api/reminders/*");
        await Act(Item(page, 1), "稍後提醒").ClickAsync();
        await Submit(page).ClickAsync();
        await Expect(Problem(page)).ToContainTextAsync("連不到服務");
        await page.Clock.SetFixedTimeAsync(DateTime.Parse("2026-12-22T05:30:00Z").ToUniversalTime()); // 已過目標時間，仍須沿用
        await Submit(page).ClickAsync();
        await Expect(Item(page, 1).Locator(".when")).ToContainTextAsync("13:00");
        Assert.Equal(["1 2026-12-22T13:00:00+08:00 Pending 2"], await Reminders(id));

        await Button(page, "新增提醒").ClickAsync();
        await Pick(page, "2026-12-22", "12:00");
        await Submit(page).ClickAsync();
        await Expect(Item(page, 2)).ToBeVisibleAsync();
        Assert.Equal(2, (await Reminders(id)).Length);
    }

    [Fact]
    public async Task 通知停用時說明原因並保留輸入_仍可查閱與取消()
    {
        var id = await _app.Add("看診");
        Fill(id, 1, "2026-12-23T00:00:00Z");
        Fill(id, 1, "2026-12-21T00:00:00Z", "Unknown");
        var page = await Login();
        await OpenReminders(page, id);
        await Button(page, "新增提醒").ClickAsync();
        await Pick(page, "2026-12-24", "08:00");
        await Submit(page).ClickAsync();
        await Expect(Problem(page)).ToContainTextAsync("通知目前停用");
        await Expect(page.GetByLabel("提醒日期")).ToHaveValueAsync("2026-12-24");
        await Act(Dialog(page), "返回").ClickAsync();
        foreach (var reminder in new[] { 1, 2 })
        {
            await Act(Item(page, reminder), "取消提醒").ClickAsync();
            await Submit(page).ClickAsync();
            await Expect(Item(page, reminder).Locator(".when")).ToContainTextAsync("已取消");
        }
        Assert.Equal(["1 2026-12-23T08:00:00+08:00 Cancelled 2", "2 2026-12-21T08:00:00+08:00 Cancelled 2"], await Reminders(id));
    }

    [Fact]
    public async Task 唯讀_token_可查閱提醒_異動時說明沒有權限()
    {
        await Enable();
        var id = await _app.Add("看診");
        await Remind(id, "2026-12-23T08:00:00+08:00");
        var page = await Login(client: TestApp.Viewer);
        await OpenReminders(page, id);
        await Act(Item(page, 1), "取消提醒").ClickAsync();
        await Submit(page).ClickAsync();
        await Expect(Problem(page)).ToContainTextAsync("只有讀取權限");
        Assert.Equal(["1 2026-12-23T08:00:00+08:00 Pending 1"], await Reminders(id));
    }

    [Fact]
    public async Task 開啟後待辦被結束時說明原因_不再提供設定時間()
    {
        await Enable();
        var id = await _app.Add("看診");
        await Remind(id, "2026-12-23T08:00:00+08:00");
        var page = await Login();
        await OpenReminders(page, id);
        await Act(Item(page, 1), "改期").ClickAsync();
        await Pick(page, "2026-12-24", "08:00");
        await _app.SetStatus(id, 1, "Done");
        await Submit(page).ClickAsync();
        await Expect(Problem(page)).ToContainTextAsync("這筆待辦已經結束");
        await Expect(page.GetByLabel("提醒日期")).ToHaveValueAsync("2026-12-24");
        await Expect(Item(page, 1).Locator(".when")).ToContainTextAsync("已取消");
        await Act(Dialog(page), "返回").ClickAsync();
        await Expect(Dialog(page)).ToContainTextAsync("要先改回待辦");
        await Expect(Button(page, "新增提醒")).ToHaveCountAsync(0);
        await Expect(Item(page, 1).GetByRole(AriaRole.Button)).ToHaveCountAsync(0);
        Assert.Equal(["1 2026-12-23T08:00:00+08:00 Cancelled 2"], await Reminders(id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 提醒版本衝突時列出雙方內容_由使用者決定是否套用(bool apply)
    {
        await Enable();
        var id = await _app.Add("看診");
        await Remind(id, "2026-12-23T08:00:00+08:00");
        var page = await Login(320);
        await OpenReminders(page, id);
        await Act(Item(page, 1), "改期").ClickAsync();
        await Pick(page, "2026-12-24", "08:00");
        await Change(1, 1, "2026-12-25T09:00:00+08:00");
        await Submit(page).ClickAsync();
        await Expect(Problem(page)).ToContainTextAsync("這個提醒剛被改過");
        await Expect(Problem(page)).ToContainTextAsync("12/25（五） 09:00");
        await Expect(Problem(page)).ToContainTextAsync("12/24（四） 08:00");
        await Expect(page.GetByLabel("提醒日期")).ToHaveValueAsync("2026-12-24");
        Assert.True(await Dialog(page).EvaluateAsync<bool>("d => d.scrollWidth <= innerWidth"), "衝突畫面需要橫向捲動");
        Assert.Equal(["1 2026-12-25T09:00:00+08:00 Pending 2"], await Reminders(id));

        await Button(page, apply ? "仍要套用我的修改" : "保留目前內容").ClickAsync();
        await Expect(Dialog(page).Locator("form")).ToHaveCountAsync(0);
        await Expect(Item(page, 1).Locator(".when")).ToContainTextAsync(apply ? "12/24（四） 08:00" : "12/25（五） 09:00");
        Assert.Equal([apply ? "1 2026-12-24T08:00:00+08:00 Pending 3" : "1 2026-12-25T09:00:00+08:00 Pending 2"], await Reminders(id));
    }

    [Theory]
    [InlineData("送出", "已經有結果", "已送出")]
    [InlineData("取消", "剛被改過", "已取消")]
    public async Task 取消前提醒已送出或已被取消_更新內容而不假裝成功(string other, string message, string status)
    {
        await Enable();
        var id = await _app.Add("看診");
        await Remind(id, "2026-12-22T10:00:00+08:00");
        var page = await Login();
        await OpenReminders(page, id);
        await Act(Item(page, 1), "取消提醒").ClickAsync();
        await (other == "送出" ? At("2026-12-22T10:00:00+08:00") : Change(1, 1));
        await Submit(page).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync(message);
        await Expect(Item(page, 1).Locator(".when")).ToContainTextAsync(status);
        await Expect(Dialog(page).Locator("form")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task 已過的時間不會建立提醒_並說明要重新選擇()
    {
        await Enable();
        var id = await _app.Add("看診");
        var page = await Login();
        await OpenReminders(page, id);
        await Button(page, "新增提醒").ClickAsync();
        await Submit(page).ClickAsync(); // 日期與時間必填
        await Expect(page.GetByLabel("提醒日期")).ToBeFocusedAsync();
        await Pick(page, "2026-12-22", "08:59");
        await Submit(page).ClickAsync();
        await Expect(Problem(page)).ToContainTextAsync("這個時間已經過了");
        Assert.Empty(await Reminders(id));
        await Pick(page, "2026-12-22", "09:30");
        await Submit(page).ClickAsync();
        await Expect(Item(page, 1)).ToBeVisibleAsync();
    }

    [Fact]
    public async Task 沒收到回應後返回_重新讀取實際結果()
    {
        await Enable();
        var id = await _app.Add("看診");
        await Remind(id, "2026-12-23T08:00:00+08:00");
        var page = await Login();
        await OpenReminders(page, id);
        await Lose(page, "**/api/reminders/*");
        await Act(Item(page, 1), "取消提醒").ClickAsync();
        await Submit(page).ClickAsync();
        await Expect(Problem(page)).ToContainTextAsync("連不到服務");
        await Expect(Dialog(page).GetByRole(AriaRole.Button, new() { Name = "新增提醒" })).ToHaveCountAsync(0); // 先處理完這一項，才能做下一項

        // 仍讀不到時要說明，不可讓人以為畫面上的舊狀態就是結果
        await page.RouteAsync("**/api/reminders?taskId=*", route => route.AbortAsync(), new() { Times = 1 });
        await Act(Dialog(page), "返回").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync("讀不到最新內容");
        await Button(page, "重新讀取").ClickAsync();
        await Expect(Item(page, 1).Locator(".when")).ToContainTextAsync("已取消");
    }

    [Theory]
    [InlineData("返回")]
    [InlineData("關閉")]
    public async Task 新增提醒沒收到回應就離開_清單仍顯示實際建立的提醒(string leave)
    {
        await Enable();
        var id = await _app.Add("看診");
        var page = await Login();
        await OpenReminders(page, id);
        await Lose(page, "**/api/reminders");
        await Button(page, "新增提醒").ClickAsync();
        await Pick(page, "2026-12-22", "18:00");
        await Submit(page).ClickAsync();
        await Expect(Problem(page)).ToContainTextAsync("連不到服務");
        await Act(Dialog(page), leave).ClickAsync();
        if (leave == "返回")
            await Act(Dialog(page), "關閉").ClickAsync();
        await Button(page, "關閉").ClickAsync();
        await Expect(Next(page, id)).ToHaveTextAsync("提醒 今天 18:00");
    }

    [Fact]
    public async Task 已改期但讀不到最新內容時說明並可重新讀取()
    {
        await Enable();
        var id = await _app.Add("看診");
        await Remind(id, "2026-12-23T08:00:00+08:00");
        var page = await Login();
        await OpenReminders(page, id);
        await page.RouteAsync("**/api/reminders?taskId=*", route => route.AbortAsync(), new() { Times = 1 });
        await Act(Item(page, 1), "稍後提醒").ClickAsync();
        await Submit(page).ClickAsync();
        await Expect(Dialog(page).Locator("form")).ToHaveCountAsync(0);
        await Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync("讀不到最新內容");
        await Button(page, "重新讀取").ClickAsync();
        await Expect(Item(page, 1).Locator(".when")).ToContainTextAsync("09:00");
    }

    [Fact]
    public async Task 提醒儲存時若有其他提示_之後的復原仍可點選()
    {
        await Enable();
        var id = await _app.Add("看診", new { dueDate = "2026-12-22" });
        await Remind(id, "2026-12-23T08:00:00+08:00");
        var page = await Login();
        await Row(page, id).ClickAsync();
        await Button(page, "提醒與投遞紀錄").ClickAsync();
        await Act(Item(page, 1), "稍後提醒").ClickAsync();
        await page.RouteAsync("**/api/summary", route => route.AbortAsync(), new() { Times = 1 });
        await Return(page);
        await Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync("連不到服務");
        await Submit(page).ClickAsync();
        await Expect(Item(page, 1).Locator(".when")).ToContainTextAsync("09:00");
        await Act(Dialog(page), "關閉").ClickAsync();
        await Button(page, "關閉").ClickAsync();
        await Button(page, "完成「看診」").ClickAsync();
        await Button(page, "復原").ClickAsync();
        await Shows(page, [id]);
    }

    [Fact]
    public async Task 查看提醒時_token_失效_關閉並清空內容()
    {
        var id = await _app.Add("看診");
        Fill(id, 1, "2026-12-23T00:00:00Z");
        var page = await Login();
        await OpenReminders(page, id);
        await _app.Remove("phone");
        await Return(page);
        await Expect(page.GetByLabel("Token")).ToBeVisibleAsync();
        await Expect(Dialog(page)).ToBeHiddenAsync();
        await Expect(Dialog(page)).Not.ToContainTextAsync("看診");
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 手機在其他時區時_提醒仍以台北時間顯示與設定()
    {
        await Enable();
        var id = await _app.Add("看診");
        await Remind(id, "2026-12-23T00:30:00+08:00");
        var page = await Login(zone: "America/New_York");
        await OpenReminders(page, id);
        await Act(Item(page, 1), "稍後提醒").ClickAsync();
        await Expect(Item(page, 1)).ToContainTextAsync("改到 12/23（三） 01:30 再提醒");
        await Submit(page).ClickAsync();
        await Expect(Item(page, 1).Locator(".when")).ToContainTextAsync("12/23（三） 01:30");
        await Button(page, "新增提醒").ClickAsync();
        await Pick(page, "2026-12-22", "10:00");
        await Submit(page).ClickAsync();
        await Expect(Item(page, 2)).ToBeVisibleAsync();
        Assert.Equal(["1 2026-12-23T01:30:00+08:00 Pending 2", "2 2026-12-22T10:00:00+08:00 Pending 1"], await Reminders(id));
    }

    [Fact]
    public async Task 稍後提醒的時間在送出前已過_說明如何重新開始()
    {
        await Enable();
        var id = await _app.Add("看診");
        await Remind(id, "2026-12-22T10:00:00+08:00");
        var page = await Login();
        await OpenReminders(page, id);
        await Act(Item(page, 1), "稍後提醒").ClickAsync();
        _app.Clock.Now = DateTimeOffset.Parse("2026-12-22T11:30:00+08:00");
        await Submit(page).ClickAsync();
        await Expect(Problem(page)).ToContainTextAsync("返回後再按一次稍後提醒");
    }

    [Fact]
    public async Task 結束待辦後重查提醒_重新開啟也不會恢復()
    {
        await Enable();
        var id = await _app.Add("看診", new { dueDate = "2026-12-22" });
        await Remind(id, "2026-12-22T18:00:00+08:00");
        var page = await Login();
        await Tab(page, "提醒").ClickAsync();
        await Shows(page, [1]);
        await Row(page, 1).ClickAsync();
        await Sheet(page).GetByLabel("狀態").SelectOptionAsync("Done");
        await Save(page).ClickAsync();
        await Expect(page.Locator("#list")).ToContainTextAsync("沒有即將到來的提醒");
        await _app.SetStatus(id, 2, "Todo");
        await page.RunAndWaitForResponseAsync(() => Tab(page, "今天").ClickAsync(), "**/api/reminders?*");
        await Expect(Row(page, id)).ToBeVisibleAsync();
        await page.WaitForTimeoutAsync(200);
        await Expect(Next(page, id)).ToBeHiddenAsync();
    }

    // 瀏覽器不允許連續兩次攔下返回鍵，第二次一定會關閉畫面。
    [Fact]
    public async Task 提醒儲存途中不可操作其他提醒_連按返回鍵後失敗時仍會看到原因與輸入()
    {
        await Enable();
        var id = await _app.Add("看診");
        await Remind(id, "2026-12-24T08:00:00+08:00");
        var page = await Login();
        await OpenReminders(page, id);
        var release = new TaskCompletionSource();
        await page.RouteAsync("**/api/reminders", async route => { await release.Task; await route.AbortAsync(); });
        await Button(page, "新增提醒").ClickAsync();
        await Pick(page, "2026-12-23", "08:00");
        await Submit(page).ClickAsync();
        Assert.True(await Item(page, 1).EvaluateAsync<bool>("item => item.closest('[inert]') !== null"));
        await Act(Dialog(page), "關閉").ClickAsync();
        for (var i = 0; i < 4; i++)
            await page.Keyboard.PressAsync("Escape");
        release.SetResult();
        await Expect(Problem(page)).ToContainTextAsync("連不到服務");
        await Expect(page.GetByLabel("提醒時間")).ToHaveValueAsync("08:00");
    }

    [Fact]
    public async Task 切回畫面時更新投遞結果_正在輸入時不重畫()
    {
        await Enable();
        var id = await _app.Add("看診");
        await Remind(id, "2026-12-22T10:00:00+08:00");
        var page = await Login();
        await OpenReminders(page, id);
        await Expect(Item(page, 1).Locator(".when")).ToContainTextAsync("等待送出");
        await At("2026-12-22T10:00:00+08:00");
        await Return(page);
        await Expect(Item(page, 1).Locator(".when")).ToContainTextAsync("已送出");
        await Button(page, "新增提醒").ClickAsync();
        await page.GetByLabel("提醒時間").FillAsync("12:00");
        await page.RunAndWaitForResponseAsync(() => Return(page), "**/api/reminders?taskId=*");
        await page.WaitForTimeoutAsync(200);
        await Expect(page.GetByLabel("提醒時間")).ToBeFocusedAsync();
        await Expect(page.GetByLabel("提醒時間")).ToHaveValueAsync("12:00");
    }

    /// <summary>建立 101 筆同一待辦的提醒，開啟第一頁的第一筆後，由另一端改到最晚，使它移到第二頁。</summary>
    async Task<(IPage Page, int TaskId)> MovedAway(string action, int width = 390)
    {
        await Enable();
        var id = await _app.Add("看診");
        Fill(id, 101, "2026-12-23T00:00:00Z");
        var page = await Login(width);
        await OpenReminders(page, id);
        await Act(Item(page, 1), action).ClickAsync();
        if (action == "改期")
            await Pick(page, "2026-12-24", "08:00");
        await Change(1, 1, "2026-12-31T09:00:00+08:00");
        return (page, id);
    }

    /// <summary>提醒的「時間 狀態 版本」，直接讀取資料庫。</summary>
    string Stored(int id) => _app.Sql<string>($"SELECT RemindAtUtc || ' ' || Status || ' ' || Version FROM Reminders WHERE Id={id}");

    /// <summary>目標以外的提醒都沒有被改過。</summary>
    void OthersUntouched() => Assert.Equal(100, _app.Sql<int>("SELECT COUNT(*) FROM Reminders WHERE Id<>1 AND Version=1 AND Status='Pending'"));

    /// <summary>以限流回應讀取提醒的第 number 頁，只有一次。</summary>
    static Task Limit(IPage page, int number) => page.RouteAsync($"**/api/reminders?taskId=*page={number}", route => route.FulfillAsync(new()
    {
        Status = 429, ContentType = "application/json", Body = """{"code":"RATE_LIMITED","message":"請求過於頻繁，請於一分鐘後再試。"}""",
    }), new() { Times = 1 });

    [Theory]
    [InlineData("改期", "12/24（四） 08:00", "2026-12-24T00:00:00Z Pending 3")]
    [InlineData("稍後提醒", "12/23（三） 09:00", "2026-12-23T01:00:00Z Pending 3")]
    [InlineData("取消提醒", "取消提醒", "2026-12-31T01:00:00Z Cancelled 3")]
    public async Task 提醒被移到下一頁時_依編號找回並比對_確認後才寫入(string action, string mine, string stored)
    {
        var (page, _) = await MovedAway(action, 320);
        var queries = Watch(page);
        await Submit(page).ClickAsync();
        await Expect(Problem(page)).ToContainTextAsync("這個提醒剛被改過");
        await Expect(Problem(page)).ToContainTextAsync("12/31（四） 09:00，等待送出");
        await Expect(Problem(page)).ToContainTextAsync(mine);
        await Expect(Item(page, 1).Locator("form")).ToHaveCountAsync(1);
        Assert.Equal(["1", "2"], queries.Where(q => q.Contains("taskId")).Select(q => q[^1..]));
        Assert.True(await Dialog(page).EvaluateAsync<bool>("d => d.contains(document.activeElement) && document.activeElement.matches('form :is(input, button)')"), "焦點不在可操作的項目");
        Assert.Equal("2026-12-31T01:00:00Z Pending 2", Stored(1));

        await Button(page, "仍要套用我的修改").ClickAsync();
        await Expect(Dialog(page).Locator("form")).ToHaveCountAsync(0);
        Assert.Equal(stored, Stored(1));
        OthersUntouched();
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 跨頁比對後保留目前內容_不寫入()
    {
        var (page, _) = await MovedAway("改期");
        await Submit(page).ClickAsync();
        await Button(page, "保留目前內容").ClickAsync();
        await Expect(Dialog(page).Locator("form")).ToHaveCountAsync(0);
        await Expect(Item(page, 1).Locator(".when")).ToContainTextAsync("12/31（四） 09:00");
        Assert.Equal("2026-12-31T01:00:00Z Pending 2", Stored(1));
        Assert.Empty(_errors);
    }

    [Theory]
    [InlineData("限流", "請求過於頻繁")]
    [InlineData("斷線", "連不到服務")]
    [InlineData("查無", "找不到這個提醒")]
    public async Task 無法定位提醒時停止取頁_保留草稿且不可送出_可重新查詢(string cause, string message)
    {
        var (page, _) = await MovedAway("改期", 320);
        if (cause == "限流")
            await Limit(page, 2);
        else if (cause == "斷線")
            await page.RouteAsync("**/api/reminders?taskId=*page=2", route => route.AbortAsync(), new() { Times = 1 });
        else // 兩頁之間再次移動，目標恰好不在讀到的任何一頁
            await page.RouteAsync("**/api/reminders?taskId=*page=2", async route =>
            {
                var body = JsonNode.Parse(await (await Reach(route)).TextAsync())!;
                body["items"]!.AsArray().Clear();
                await route.FulfillAsync(new() { ContentType = "application/json", Body = body.ToJsonString() });
            }, new() { Times = 1 });
        var queries = Watch(page);
        await Submit(page).ClickAsync();
        await Expect(Problem(page)).ToContainTextAsync(message);
        await Expect(Dialog(page).Locator("form")).ToContainTextAsync("原定 12/23（三） 08:00 的提醒");
        await Expect(page.GetByLabel("提醒日期")).ToHaveValueAsync("2026-12-24");
        await Expect(page.GetByLabel("提醒時間")).ToHaveValueAsync("08:00");
        await Expect(Submit(page)).ToHaveCountAsync(0);
        await Expect(Button(page, "重新查詢")).ToBeFocusedAsync();
        await page.WaitForTimeoutAsync(300);
        Assert.Equal(2, queries.Count(q => q.Contains("taskId")));
        Assert.True(await Dialog(page).EvaluateAsync<bool>("d => d.scrollWidth <= innerWidth"), "提醒畫面需要橫向捲動");
        await page.GetByLabel("提醒時間").FillAsync("08:30"); // 仍可調整草稿，按 Enter 也不會送出
        await page.GetByLabel("提醒時間").PressAsync("Enter");
        Assert.Equal("2026-12-31T01:00:00Z Pending 2", Stored(1));

        await Button(page, "重新查詢").ClickAsync();
        await Expect(Problem(page)).ToContainTextAsync("12/31（四） 09:00");
        await Expect(Problem(page)).ToContainTextAsync("12/24（四） 08:30");
        await Button(page, "仍要套用我的修改").ClickAsync();
        await Expect(Dialog(page).Locator("form")).ToHaveCountAsync(0);
        Assert.Equal("2026-12-24T00:30:00Z Pending 3", Stored(1));
        OthersUntouched();
        Assert.Empty(_errors);
    }

    [Theory]
    [InlineData("放棄")]
    [InlineData("關閉")]
    [InlineData("登出")]
    public async Task 重新查詢途中離開_較晚的回應不再影響畫面也不繼續取頁(string leave)
    {
        var (page, _) = await MovedAway("改期");
        await Limit(page, 1);
        await Submit(page).ClickAsync();
        await Expect(Button(page, "重新查詢")).ToBeVisibleAsync();
        var release = await Hold(page, "**/api/reminders?taskId=*page=1");
        var queries = Watch(page);
        await Button(page, "重新查詢").ClickAsync();
        await Expect(Dialog(page)).ToContainTextAsync("查詢中");
        if (leave == "登出")
        {
            await _app.Remove("phone");
            await Return(page);
            await Expect(page.GetByLabel("Token")).ToBeVisibleAsync();
        }
        else
            await Act(Dialog(page), leave).ClickAsync();
        if (leave == "放棄")
            await Expect(Dialog(page).Locator("form")).ToHaveCountAsync(0);
        else
            await Expect(Dialog(page)).ToBeHiddenAsync();
        var late = page.WaitForResponseAsync("**/api/reminders?taskId=*page=1");
        release();
        await late;
        await page.WaitForTimeoutAsync(300);
        Assert.DoesNotContain(queries, q => q.Contains("taskId") && q.EndsWith("page=2"));
        await Expect(Toast(page)).ToBeHiddenAsync();
        if (leave == "放棄")
            await Expect(Dialog(page).Locator("form")).ToHaveCountAsync(0);
        else
            await Expect(Dialog(page)).ToBeHiddenAsync();
        Assert.Equal("2026-12-31T01:00:00Z Pending 2", Stored(1));
        Assert.Empty(_errors);
    }

    [Theory]
    [InlineData("Cancelled", "已取消")]
    [InlineData("Sent", "已送出")]
    public async Task 取消前提醒已移到下一頁且有結果_說明目前狀態並返回(string status, string text)
    {
        var (page, _) = await MovedAway("取消提醒");
        _app.Execute($"UPDATE Reminders SET Status='{status}' WHERE Id=1");
        await Submit(page).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync($"目前是「{text}」，沒有可以取消的通知");
        await Expect(Dialog(page).Locator("form")).ToHaveCountAsync(0);
        await Expect(Item(page, 1).Locator(".when")).ToContainTextAsync(text);
        await Expect(Button(page, "新增提醒")).ToBeVisibleAsync();
        Assert.Equal($"2026-12-31T01:00:00Z {status} 2", Stored(1));
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 提醒移到下一頁且待辦已結束_改期時說明原因並可返回()
    {
        var (page, id) = await MovedAway("改期");
        await _app.SetStatus(id, 1, "Done");
        var queries = Watch(page);
        await Submit(page).ClickAsync();
        await Expect(Problem(page)).ToContainTextAsync("這筆待辦已經結束");
        await Expect(page.GetByLabel("提醒日期")).ToHaveValueAsync("2026-12-24");
        Assert.DoesNotContain(queries, q => q.Contains("taskId") && q.EndsWith("page=2")); // 已知道原因，不必再找
        await Act(Dialog(page), "返回").ClickAsync();
        await Expect(Dialog(page)).ToContainTextAsync("要先改回待辦");
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 新增提醒時待辦已結束_不逐頁尋找()
    {
        await Enable();
        var id = await _app.Add("看診");
        Fill(id, 101, "2026-12-23T00:00:00Z");
        var page = await Login();
        await OpenReminders(page, id);
        await Button(page, "新增提醒").ClickAsync();
        await Pick(page, "2026-12-24", "08:00");
        await _app.SetStatus(id, 1, "Done");
        var queries = Watch(page);
        await Submit(page).ClickAsync();
        await Expect(Problem(page)).ToContainTextAsync("這筆待辦已經結束");
        Assert.DoesNotContain(queries, q => q.Contains("taskId") && q.EndsWith("page=2"));
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 提醒儲存後_重新讀取完成前關閉_不出錯且結果已寫入()
    {
        await Enable();
        var id = await _app.Add("看診");
        Fill(id, 1, "2026-12-23T00:00:00Z");
        var page = await Login();
        await OpenReminders(page, id);
        await Act(Item(page, 1), "改期").ClickAsync();
        await Pick(page, "2026-12-24", "08:00");
        var release = await Hold(page, "**/api/reminders?taskId=*");
        await Submit(page).ClickAsync();
        await Expect(Toast(page)).ToBeVisibleAsync();
        await Act(Dialog(page), "關閉").ClickAsync();
        await Expect(Dialog(page)).ToBeHiddenAsync();
        var late = page.WaitForResponseAsync("**/api/reminders?taskId=*");
        release();
        await late;
        await page.WaitForTimeoutAsync(300);
        await Expect(Dialog(page)).ToBeHiddenAsync();
        Assert.Equal("2026-12-24T00:00:00Z Pending 2", Stored(1));
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 查不到提醒時清空日期_先要求填寫才重新查詢()
    {
        var (page, _) = await MovedAway("改期");
        await Limit(page, 2);
        await Submit(page).ClickAsync();
        await Expect(Button(page, "重新查詢")).ToBeFocusedAsync();
        await page.GetByLabel("提醒日期").FillAsync("");
        var queries = Watch(page);
        await Button(page, "重新查詢").ClickAsync();
        await Expect(page.GetByLabel("提醒日期")).ToBeFocusedAsync();
        Assert.DoesNotContain(queries, q => q.Contains("taskId"));
        await Pick(page, "2026-12-25", "08:00");
        await Button(page, "重新查詢").ClickAsync();
        await Expect(Problem(page)).ToContainTextAsync("12/25（五） 08:00");
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 填寫期間提醒已移出第一頁又沒收到回應_草稿仍在且重送不重複()
    {
        await Enable();
        var id = await _app.Add("看診");
        Fill(id, 101, "2026-12-23T00:00:00Z");
        var page = await Login();
        await OpenReminders(page, id);
        await Act(Item(page, 1), "改期").ClickAsync();
        await Pick(page, "2026-12-31", "08:00"); // 改完就會排到第二頁
        await Lose(page, "**/api/reminders/1");
        await Submit(page).ClickAsync();
        await Expect(Problem(page)).ToContainTextAsync("連不到服務");
        await page.RunAndWaitForResponseAsync(() => Return(page), "**/api/reminders?taskId=*"); // 背景更新後，這一頁已沒有它
        await page.WaitForTimeoutAsync(200);
        await page.RouteAsync("**/api/reminders/1", route => route.AbortAsync(), new() { Times = 1 });
        await Submit(page).ClickAsync();
        await Expect(Problem(page)).ToContainTextAsync("連不到服務");
        await Expect(page.GetByLabel("提醒日期")).ToHaveValueAsync("2026-12-31");
        await Submit(page).ClickAsync();
        await Expect(Dialog(page).Locator("form")).ToHaveCountAsync(0);
        Assert.Equal("2026-12-31T00:00:00Z Pending 2", Stored(1));
        Assert.Empty(_errors);
    }
}
