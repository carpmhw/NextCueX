using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace NextCueX.Tests;

/// <summary>手機頁的卡片快捷操作與批次整理。</summary>
public sealed partial class WorkspacePageTests
{
    static ILocator Card(IPage page, int id) => page.Locator($"#list [data-id='{id}']");
    static ILocator Batch(IPage page) => page.Locator("#batch");
    static ILocator Outcome(IPage page, string group) => Batch(page).Locator("section", new() { HasText = group });

    /// <summary>展開一筆待辦的快捷操作並點選其中一項。</summary>
    static async Task Quick(IPage page, int id, string action)
    {
        await Card(page, id).Locator(".act").ClickAsync();
        await Act(Card(page, id).Locator(".quick"), action).ClickAsync();
    }

    /// <summary>重新讀取一筆待辦的整理結果。</summary>
    async Task<string> Brief(int id)
    {
        var task = await _app.Task(id);
        return string.Join(' ', new[] { "dueDate", "dueAt", "priority", "project", "status", "version" }.Select(f => task[f]?.ToString()).Where(v => v is not null));
    }

    static ILocator Toast(IPage page) => page.GetByRole(AriaRole.Status).And(page.Locator("#toast"));

    [Fact]
    public async Task 快捷操作依序改明天與延一週_保留時刻_並設重要與移專案_回顧日與提醒不變()
    {
        await Enable();
        var id = await _app.Add("看診", new { dueAt = "2026-12-20T18:30:15+08:00", reviewDate = "2026-12-22", project = "健康", notes = "備註" });
        await Remind(id, "2026-12-23T08:00:00+08:00");
        var page = await Login(320);
        await Tab(page, "待回顧").ClickAsync();
        await Quick(page, id, "明天");
        await Expect(Toast(page)).ToHaveTextAsync("期限改到 12/23（三） 18:30");
        Assert.Equal("2026-12-23T18:30:15+08:00 Normal 健康 Inbox 2", await Brief(id));
        await Expect(Card(page, id).Locator(".quick")).ToHaveCountAsync(0);
        await Quick(page, id, "延一週");
        await Expect(Toast(page)).ToHaveTextAsync("期限改到 12/30（三） 18:30");
        await Quick(page, id, "設為重要");
        await Expect(Toast(page)).ToHaveTextAsync("已設為重要");
        await Card(page, id).Locator(".act").ClickAsync();
        await Expect(Act(Card(page, id), "設為重要")).ToHaveCountAsync(0); // 已經是重要
        await Act(Card(page, id), "移專案").ClickAsync();
        await Expect(Card(page, id).GetByLabel("專案", new() { Exact = true })).ToHaveValueAsync("健康");
        await Expect(Card(page, id).GetByLabel("專案", new() { Exact = true })).ToBeFocusedAsync();
        await Card(page, id).GetByLabel("專案", new() { Exact = true }).FillAsync("家庭");
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"), "快捷操作需要橫向捲動");
        await Act(Card(page, id), "移過去").ClickAsync();
        await Expect(Toast(page)).ToHaveTextAsync("已移到「家庭」");

        Assert.Equal("2026-12-30T18:30:15+08:00 High 家庭 Inbox 5", await Brief(id));
        var task = await _app.Task(id);
        Assert.Equal("2026-12-22 備註 Asia/Taipei", $"{task["reviewDate"]} {task["notes"]} {task["timeZone"]}");
        Assert.Equal(["1 2026-12-23T08:00:00+08:00 Pending 1"], await Reminders(id));
        Assert.Equal(["dueAtUtc", "dueAtUtc", "priority", "project"], (await _app.Events(id)).Skip(1).SelectMany(e => e!["changes"]!.AsObject().Select(c => c.Key)));
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 延一週由原期限起算_沒有期限由今天起算_純日期不補時刻_並可移出專案()
    {
        var dated = await _app.Add("純日期", new { dueDate = "2026-12-28", project = "工作" });
        var none = await _app.Add("沒有期限", new { dateHint = "過陣子" });
        var old = await _app.Add("早就過期", new { dueDate = "2026-12-01" });
        var page = await Login();
        await Tab(page, "收件匣").ClickAsync();
        await Quick(page, dated, "延一週");
        await Expect(Toast(page)).ToHaveTextAsync("期限改到 2027/1/4（一）");
        await Quick(page, none, "延一週");
        await Expect(Toast(page)).ToHaveTextAsync("期限改到 12/29（二），時間原話已移除");
        await Quick(page, old, "延一週");
        await Expect(Toast(page)).ToHaveTextAsync("期限改到 12/8（二），期限已經過了");
        await Card(page, dated).Locator(".act").ClickAsync();
        await Act(Card(page, dated), "移專案").ClickAsync();
        await Card(page, dated).GetByLabel("專案", new() { Exact = true }).FillAsync("");
        await Act(Card(page, dated), "移過去").ClickAsync();
        await Expect(Toast(page)).ToHaveTextAsync("已移出專案");

        Assert.Equal("2027-01-04 Normal Inbox 3", await Brief(dated));
        Assert.Equal("2026-12-29 Normal Inbox 2", await Brief(none));
        Assert.Null((await _app.Task(none))["dateHint"]);
        Assert.Equal("2026-12-08 Normal Inbox 2", await Brief(old));
    }

    [Theory]
    [InlineData("2026-03-01T02:30:00-05:00", "沒有 02:30")] // 2026-03-08 02:00 直接跳到 03:00
    [InlineData("2026-10-25T01:30:00-04:00", "01:30 會出現兩次")] // 2026-11-01 02:00 撥回 01:00
    public async Task 跨夏令時間時刻不存在或重複時不送出(string dueAt, string reason)
    {
        var id = await _app.Add("紐約會議", new { dueAt, timeZone = "America/New_York" });
        var page = await Login();
        await Tab(page, "收件匣").ClickAsync();
        await Quick(page, id, "延一週");
        await Expect(Toast(page)).ToContainTextAsync(reason);
        Assert.Equal(1, (int)(await _app.Task(id))["version"]!);
    }

    [Fact]
    public async Task 跨夏令時間時保留當地時刻並更新時差()
    {
        var id = await _app.Add("紐約會議", new { dueAt = "2026-03-03T09:00:00-05:00", timeZone = "America/New_York" });
        var page = await Login(zone: "Pacific/Kiritimati");
        await Tab(page, "收件匣").ClickAsync();
        await Quick(page, id, "延一週");
        await Expect(Toast(page)).ToContainTextAsync("期限改到 3/10（二） 09:00");
        Assert.Equal("2026-03-10T09:00:00-04:00 America/New_York", $"{(await _app.Task(id))["dueAt"]} {(await _app.Task(id))["timeZone"]}");
    }

    [Fact]
    public async Task 快捷操作遇到衝突_規則限制_唯讀與斷線時不誤寫()
    {
        var id = await _app.Add("報價單");
        var someday = await _app.Add("學吉他", new { status = "Someday" });
        var page = await Login();
        await Tab(page, "收件匣").ClickAsync();
        await Expect(Row(page, id)).ToBeVisibleAsync();
        await _app.Patch(id, 1, new { dueDate = "2026-12-31" });
        await Quick(page, id, "明天");
        await Expect(Toast(page)).ToContainTextAsync("剛被改過");
        await Expect(Row(page, id)).ToContainTextAsync("12/31");
        Assert.Equal("2026-12-31 Normal Inbox 2", await Brief(id));

        await Lose(page, $"**/api/tasks/{id}");
        await Act(Card(page, id).Locator(".quick"), "明天").ClickAsync(); // 更新後仍展開，可直接再按
        await Expect(Toast(page)).ToContainTextAsync("連不到服務");
        await Button(page, "再試一次").ClickAsync();
        await Expect(Toast(page)).ToContainTextAsync("期限改到 12/23");
        Assert.Equal("2026-12-23 Normal Inbox 3", await Brief(id));

        await Tab(page, "搜尋").ClickAsync();
        await Quick(page, someday, "明天");
        await Expect(Toast(page)).ToContainTextAsync("「以後再說」不能有期限");
        Assert.Equal("Normal Someday 1", await Brief(someday));

        var viewer = await Login(client: TestApp.Viewer);
        await Tab(viewer, "收件匣").ClickAsync();
        await Quick(viewer, id, "設為重要");
        await Expect(Toast(viewer)).ToContainTextAsync("只有讀取權限");
        Assert.Equal("2026-12-23 Normal Inbox 3", await Brief(id));
    }

    [Fact]
    public async Task 已結束的待辦沒有快捷操作_只能選取()
    {
        var id = await _app.Add("做完");
        await _app.SetStatus(id, 1, "Done");
        var page = await Login();
        await Tab(page, "搜尋").ClickAsync();
        await Chip(page, "已完成").ClickAsync();
        await Card(page, id).Locator(".act").ClickAsync();
        await Expect(Card(page, id).Locator(".quick button")).ToHaveTextAsync(["選取多筆"]);
    }

    /// <summary>進入選取模式並勾選指定的待辦。</summary>
    static async Task Select(IPage page, params int[] ids)
    {
        await Quick(page, ids[0], "選取多筆");
        foreach (var id in ids.Skip(1))
            await Card(page, id).GetByRole(AriaRole.Checkbox).CheckAsync();
        await Expect(page.Locator("#picked")).ToContainTextAsync($"已選 {ids.Length} 筆");
    }

    /// <summary>選擇動作、填入新的值並確認送出。</summary>
    static async Task Apply(IPage page, string action, string value)
    {
        await Button(page, action).ClickAsync();
        var input = Batch(page).Locator("#batch-value");
        await (action == "改狀態" ? input.SelectOptionAsync(value) : input.FillAsync(value));
        await Batch(page).Locator("button[type=submit]").ClickAsync();
    }

    [Fact]
    public async Task 批次改期限先列出內容再逐筆送出_沒勾選的不變_每筆一筆歷程()
    {
        var dated = await _app.Add("純日期", new { dueDate = "2026-12-20" });
        var timed = await _app.Add("含時刻", new { dueAt = "2026-12-20T18:00:00+09:00", timeZone = "Asia/Tokyo" });
        var other = await _app.Add("沒勾選", new { dueDate = "2026-12-20" });
        var page = await Login(320);
        await Tab(page, "逾期").ClickAsync();
        await Select(page, dated, timed);
        await Expect(page.Locator("nav[aria-label=清單]")).ToBeHiddenAsync();
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"), "選取模式需要橫向捲動");
        await Button(page, "改期限").ClickAsync();
        await Expect(Batch(page).GetByRole(AriaRole.Heading)).ToContainTextAsync("改 2 筆的期限");
        await Expect(Batch(page).Locator("li")).ToHaveTextAsync(["純日期", "含時刻"]);
        await Batch(page).Locator("button[type=submit]").ClickAsync(); // 沒選日期時不送出
        Assert.Equal("2026-12-20 Normal Inbox 1", await Brief(dated));
        await Batch(page).Locator("#batch-value").FillAsync("2026-12-28");
        await Batch(page).Locator("button[type=submit]").ClickAsync();
        await Expect(Outcome(page, "已完成修改").Locator("li")).ToHaveCountAsync(2);
        Assert.True(await Batch(page).EvaluateAsync<bool>("d => d.scrollWidth <= innerWidth"), "批次畫面需要橫向捲動");
        await Act(Batch(page), "關閉").ClickAsync();

        await Shows(page, [other]);
        await Expect(page.Locator("#picked")).ToBeHiddenAsync();
        await Expect(page.Locator("nav[aria-label=清單]")).ToBeVisibleAsync();
        Assert.Equal("2026-12-28 Normal Inbox 2", await Brief(dated));
        Assert.Equal("2026-12-28T18:00:00+09:00 Normal Inbox 2", await Brief(timed));
        Assert.Equal("2026-12-20 Normal Inbox 1", await Brief(other));
        foreach (var id in new[] { dated, timed })
            Assert.Equal(["chatgpt Created", "phone Updated"], (await _app.Events(id)).Select(e => $"{e!["client"]} {e["type"]}"));
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 批次改期限遇到舊版本_以後再說與夏令時間_逐筆列出且保留成功結果()
    {
        var ok = await _app.Add("正常", new { dueDate = "2026-12-20" });
        var stale = await _app.Add("被改過", new { dueDate = "2026-12-20" });
        var someday = await _app.Add("以後", new { status = "Someday" });
        var gap = await _app.Add("紐約", new { dueAt = "2026-12-20T02:30:00-05:00", timeZone = "America/New_York" });
        var last = await _app.Add("最後", new { dueDate = "2026-12-20" });
        var page = await Login(320);
        await Tab(page, "搜尋").ClickAsync();
        await Select(page, ok, stale, someday, gap, last);
        await _app.Patch(stale, 1, new { dueDate = "2026-12-31", title = "被 AI 改過" });
        await Return(page); // 清單更新後，勾選仍保留當時看到的版本
        await Expect(Row(page, stale)).ToContainTextAsync("被 AI 改過");
        await Apply(page, "改期限", "2027-03-14");

        await Expect(Outcome(page, "已完成修改").Locator("li")).ToHaveTextAsync(["正常", "最後"]);
        var failed = Outcome(page, "沒有修改").Locator("ul > li");
        await Expect(failed).ToHaveTextAsync([new Regex("被改過.*剛被改過.*12/31.*2027/3/14"), new Regex("以後.*「以後再說」不能有期限"), new Regex("紐約.*沒有 02:30")]);
        Assert.Equal("2027-03-14 Normal Inbox 2", await Brief(ok));
        Assert.Equal("2026-12-31 Normal Inbox 2", await Brief(stale));
        Assert.Equal("Normal Someday 1", await Brief(someday));
        Assert.Equal(1, (int)(await _app.Task(gap))["version"]!);
        Assert.Equal("2027-03-14 Normal Inbox 2", await Brief(last));
        await Act(Batch(page), "關閉").ClickAsync();
        await Expect(page.Locator("#picked")).ToContainTextAsync("已選 3 筆");

        // 看過差異後再送一次，才以最新版本寫入
        foreach (var id in new[] { someday, gap })
            await Card(page, id).GetByRole(AriaRole.Checkbox).UncheckAsync();
        await Apply(page, "改期限", "2027-03-15");
        await Expect(Outcome(page, "已完成修改").Locator("li")).ToHaveCountAsync(1);
        Assert.Equal("2027-03-15 Normal Inbox 3", await Brief(stale));
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 批次改狀態遇到非法轉態時列出原因_並告知停用的提醒()
    {
        await Enable();
        var open = await _app.Add("看診", new { dueDate = "2026-12-20" });
        await Remind(open, "2026-12-23T08:00:00+08:00");
        var done = await _app.Add("做完");
        await _app.SetStatus(done, 1, "Cancelled");
        var page = await Login();
        await Tab(page, "搜尋").ClickAsync();
        await FilterStatus(page).SelectOptionAsync("全部，含已結束");
        await Select(page, open, done);
        await Apply(page, "改狀態", "Done");
        await Expect(Outcome(page, "已完成修改").Locator("li")).ToHaveTextAsync([new Regex("看診.*1 個提醒已停用")]);
        await Expect(Outcome(page, "沒有修改").Locator("li")).ToHaveTextAsync([new Regex("做完.*已經結束，要先改回待辦")]);
        Assert.Equal(["Done", "Cancelled"], [(string)(await _app.Task(open))["status"]!, (string)(await _app.Task(done))["status"]!]);
        Assert.Equal(["1 2026-12-23T08:00:00+08:00 Cancelled 2"], await Reminders(open));
        await Act(Batch(page), "關閉").ClickAsync();
        await Apply(page, "改狀態", "Todo"); // 失敗的仍勾選，可改選其他狀態
        await Expect(Outcome(page, "已完成修改").Locator("li")).ToHaveTextAsync(["做完"]);
        Assert.Equal("Todo", (string?)(await _app.Task(done))["status"]);
    }

    [Fact]
    public async Task 批次途中沒收到回應時停下_再試一次只重送同一請求並繼續其餘()
    {
        foreach (var title in new[] { "甲", "乙", "丙" })
            await _app.Add(title, new { dueDate = "2026-12-20" });
        var page = await Login();
        var sent = new List<string>();
        page.Request += (_, request) =>
        {
            if (request.Method == "POST")
                sent.Add($"{new Uri(request.Url).AbsolutePath} {JsonNode.Parse(request.PostData!)!["requestId"]}");
        };
        await Tab(page, "逾期").ClickAsync();
        await Select(page, 1, 2, 3);
        await Lose(page, "**/api/tasks/2/status");
        await Apply(page, "改狀態", "Waiting");
        await Expect(Outcome(page, "已完成修改").Locator("li")).ToHaveTextAsync(["甲"]);
        await Expect(Outcome(page, "不確定有沒有改到").Locator("li")).ToHaveTextAsync([new Regex("乙.*連不到服務")]);
        await Expect(Outcome(page, "還沒送出").Locator("li")).ToHaveTextAsync(["丙"]);
        Assert.Equal(2, sent.Count);

        await Button(page, "再試這 2 筆").ClickAsync();
        await Expect(Outcome(page, "已完成修改").Locator("li")).ToHaveTextAsync(["甲", "乙", "丙"]);
        Assert.Equal(4, sent.Count);
        Assert.Equal(sent[1], sent[2]);
        Assert.Equal(3, sent.Distinct().Count());
        for (var id = 1; id <= 3; id++)
            Assert.Equal(2, (await _app.Events(id)).Count);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    public async Task 批次遇到權限不足或限流時停止後續送出(int status)
    {
        foreach (var title in new[] { "甲", "乙", "丙" })
            await _app.Add(title, new { dueDate = "2026-12-20" });
        var page = await Login(client: status == 403 ? TestApp.Viewer : TestApp.Phone);
        var sent = 0;
        page.Request += (_, request) => sent += request.Method == "POST" ? 1 : 0;
        if (status == 429)
            await page.RouteAsync("**/api/tasks/*/status", route => route.FulfillAsync(new()
            {
                Status = 429, ContentType = "application/json", Body = """{"code":"RATE_LIMITED","message":"請求過於頻繁，請於一分鐘後再試。"}""",
            }), new() { Times = 1 });
        await Tab(page, "逾期").ClickAsync();
        await Select(page, 1, 2, 3);
        await Apply(page, "改狀態", "Done");
        await Expect(Outcome(page, "還沒送出").Locator("li")).ToHaveCountAsync(status == 403 ? 2 : 3);
        await Expect(Batch(page)).ToContainTextAsync(status == 403 ? "只有讀取權限" : "請求過於頻繁");
        Assert.Equal(1, sent);
        Assert.Equal(3, (int)(await _app.Get("/api/tasks?status=Inbox"))["total"]!);
        await Expect(Batch(page).GetByText("再試這")).ToHaveCountAsync(status == 403 ? 0 : 1);
        if (status == 403)
            return;
        await Button(page, "再試這 3 筆").ClickAsync();
        await Expect(Outcome(page, "已完成修改").Locator("li")).ToHaveCountAsync(3);
        Assert.Equal(3, (int)(await _app.Get("/api/tasks?status=Done"))["total"]!);
    }

    [Fact]
    public async Task 批次途中_token_失效_回到登入並清除選取()
    {
        await _app.Add("甲", new { dueDate = "2026-12-20" });
        await _app.Add("乙", new { dueDate = "2026-12-20" });
        var page = await Login();
        await page.RunAndWaitForResponseAsync(() => Tab(page, "逾期").ClickAsync(), "**/api/reminders?*"); // 最後一個查詢結束後才撤銷，才會由批次收到 401
        await Select(page, 1, 2);
        await _app.Remove("phone");
        await Apply(page, "改狀態", "Done");
        await Expect(page.GetByLabel("Token")).ToBeVisibleAsync();
        await Expect(Batch(page)).ToBeHiddenAsync();
        await Expect(Batch(page)).Not.ToContainTextAsync("甲");
        await page.GetByLabel("Token").FillAsync(TestApp.Viewer.Token);
        await Button(page, "登入").ClickAsync();
        await Shows(page, [1, 2]);
        await Expect(page.Locator("#picked")).ToBeHiddenAsync();
        await Expect(page.GetByRole(AriaRole.Checkbox)).ToHaveCountAsync(0);
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 切換檢視或條件時清除選取_展開更多時保留()
    {
        for (var i = 1; i <= 51; i++)
            await _app.Add($"待辦 {i}");
        var page = await Login();
        await Tab(page, "搜尋").ClickAsync();
        await Select(page, 1, 2);
        await Button(page, "再顯示 1 件").ClickAsync();
        await Card(page, 51).GetByRole(AriaRole.Checkbox).CheckAsync();
        await Expect(page.Locator("#picked")).ToContainTextAsync("已選 3 筆");
        await Row(page, 51).ClickAsync(); // 點整列也能取消勾選，不會開啟編輯
        await Expect(page.Locator("#picked")).ToContainTextAsync("已選 2 筆");
        await Expect(Sheet(page)).ToBeHiddenAsync();

        await FilterStatus(page).SelectOptionAsync("收件匣");
        await Expect(page.Locator("#picked")).ToBeHiddenAsync();
        await Select(page, 1);
        await Expect(Card(page, 1).GetByRole(AriaRole.Checkbox)).ToBeFocusedAsync(); // 原本的按鈕已移除，焦點不可遺失
        await Chip(page, "專案").ClickAsync();
        await Expect(page.Locator("#picked")).ToBeHiddenAsync();
        await Expect(page.GetByRole(AriaRole.Checkbox)).ToHaveCountAsync(0);
        await Select(page, 1);
        await Button(page, "取消選取").ClickAsync();
        await Expect(page.Locator("#picked")).ToBeHiddenAsync();
    }

    // 瀏覽器不允許連續兩次攔下返回鍵，第二次一定會關閉畫面。
    [Fact]
    public async Task 批次途中連按返回鍵_完成後仍會看到結果()
    {
        await _app.Add("甲", new { dueDate = "2026-12-20" });
        await _app.Add("乙", new { dueDate = "2026-12-20" });
        var page = await Login();
        await Tab(page, "逾期").ClickAsync();
        await Select(page, 1, 2);
        var release = await Hold(page, "**/api/tasks/1/status", "POST");
        await Apply(page, "改狀態", "Done");
        await Expect(Batch(page)).ToContainTextAsync("正在修改第 1 筆，共 2 筆");
        for (var i = 0; i < 4; i++)
            await page.Keyboard.PressAsync("Escape");
        release();
        await Expect(Outcome(page, "已完成修改").Locator("li")).ToHaveCountAsync(2);
        await Expect(Batch(page)).ToBeVisibleAsync();
    }

    [Fact]
    public async Task 延一週沒收到回應又重新讀取後_再試一次不會延成兩週()
    {
        var id = await _app.Add("繳費", new { dueDate = "2026-12-28" });
        var page = await Login();
        await Tab(page, "收件匣").ClickAsync();
        await Lose(page, $"**/api/tasks/{id}");
        await Quick(page, id, "延一週");
        await Expect(Toast(page)).ToContainTextAsync("不確定有沒有改到");
        await Expect(Card(page, id).Locator(".quick")).ToHaveCountAsync(0); // 收起後才不會在新內容上再延一次
        await Return(page);
        await Expect(Row(page, id)).ToContainTextAsync("1/4");
        await Button(page, "再試一次").ClickAsync();
        await Expect(Toast(page)).ToHaveTextAsync("期限改到 2027/1/4（一）");
        Assert.Equal("2027-01-04 Normal Inbox 2", await Brief(id));
    }

    [Fact]
    public async Task 批次途中登出再以其他帳號登入_不會繼續送出其餘()
    {
        foreach (var title in new[] { "甲", "乙", "丙" })
            await _app.Add(title, new { dueDate = "2026-12-20" });
        var page = await Login();
        await Tab(page, "逾期").ClickAsync();
        await Select(page, 1, 2, 3);
        var (reached, release) = (new TaskCompletionSource(), new TaskCompletionSource());
        await page.RouteAsync("**/api/tasks/1/status", async route =>
        {
            var response = await Reach(route);
            reached.SetResult();
            await release.Task;
            await route.FulfillAsync(new() { Response = response });
        });
        await Apply(page, "改狀態", "Done");
        await reached.Task;
        await _app.Remove("phone");
        await Return(page);
        await Expect(page.GetByLabel("Token")).ToBeVisibleAsync();
        await page.GetByLabel("Token").FillAsync(TestApp.Claude.Token);
        await Button(page, "登入").ClickAsync();
        await Shows(page, [2, 3]);
        var late = page.WaitForResponseAsync("**/api/tasks/1/status");
        release.SetResult();
        await late;
        await page.WaitForTimeoutAsync(300);
        Assert.Equal(["Done", "Inbox", "Inbox"], [(string)(await _app.Task(1))["status"]!, (string)(await _app.Task(2))["status"]!, (string)(await _app.Task(3))["status"]!]);
        await Expect(Batch(page)).ToBeHiddenAsync();
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 改變條件後清單還沒更新時_立即離開選取且操作正常()
    {
        var id = await _app.Add("甲");
        var page = await Login();
        await Tab(page, "搜尋").ClickAsync();
        await Select(page, id);
        await page.RouteAsync("**/api/tasks?*", route => route.AbortAsync());
        await FilterStatus(page).SelectOptionAsync("收件匣");
        await Expect(page.Locator("#picked")).ToBeHiddenAsync();
        await Expect(page.GetByRole(AriaRole.Checkbox)).ToHaveCountAsync(0);
        await page.RunAndWaitForResponseAsync(() => Quick(page, id, "明天"), $"**/api/tasks/{id}");
        Assert.Equal("2026-12-23 Normal Inbox 2", await Brief(id));
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 批次部分成功後遇到限流_再試時不重送已成功的()
    {
        foreach (var title in new[] { "甲", "乙", "丙" })
            await _app.Add(title, new { dueDate = "2026-12-20" });
        var page = await Login();
        await page.RouteAsync("**/api/tasks/2/status", route => route.FulfillAsync(new()
        {
            Status = 429, ContentType = "application/json", Body = """{"code":"RATE_LIMITED","message":"請求過於頻繁，請於一分鐘後再試。"}""",
        }), new() { Times = 1 });
        await Tab(page, "逾期").ClickAsync();
        await Select(page, 1, 2, 3);
        await Apply(page, "改狀態", "Done");
        await Expect(Outcome(page, "已完成修改").Locator("li")).ToHaveTextAsync(["甲"]);
        await Expect(Outcome(page, "還沒送出").Locator("li")).ToHaveTextAsync(["乙", "丙"]);
        await Button(page, "再試這 2 筆").ClickAsync();
        await Expect(Outcome(page, "已完成修改").Locator("li")).ToHaveTextAsync(["甲", "乙", "丙"]);
        for (var id = 1; id <= 3; id++)
            Assert.Equal(2, (await _app.Events(id)).Count);
        await Act(Batch(page), "關閉").ClickAsync();
        await Expect(page.Locator("#top h1")).ToBeFocusedAsync(); // 原本的按鈕已隱藏，焦點不可遺失
    }

    [Fact]
    public async Task 取消選取後焦點回到原本的待辦_較慢的結果不會搶走正在輸入的焦點()
    {
        var first = await _app.Add("甲");
        var second = await _app.Add("乙");
        var page = await Login();
        await Tab(page, "收件匣").ClickAsync();
        await Select(page, second);
        await Button(page, "取消選取").ClickAsync();
        await Expect(Card(page, second).Locator(".act")).ToBeFocusedAsync();

        var release = await Hold(page, $"**/api/tasks/{first}", "PATCH");
        await Quick(page, first, "設為重要");
        await Quick(page, second, "移專案");
        var input = Card(page, second).GetByLabel("專案", new() { Exact = true });
        await input.FillAsync("打到一半");
        release();
        await Expect(Toast(page)).ToHaveTextAsync("已設為重要");
        await Expect(input).ToBeFocusedAsync();
        await Expect(input).ToHaveValueAsync("打到一半");
    }

    [Theory]
    [InlineData("2026-03-08", "01:30", "2026-03-08T01:30:00-05:00")]
    [InlineData("2026-11-01", "00:30", "2026-11-01T00:30:00-04:00")]
    [InlineData("2026-03-08", "02:30", "沒有 02:30")]
    [InlineData("2026-11-01", "01:30", "01:30 會出現兩次")]
    public async Task 編輯時刻在夏令時間切換當天也正確_無法判斷時不儲存(string date, string time, string expected)
    {
        var id = await _app.Add("紐約會議", new { dueAt = "2026-02-01T09:00:00-05:00", timeZone = "America/New_York" });
        var page = await Login();
        await Tab(page, "收件匣").ClickAsync();
        await Row(page, id).ClickAsync();
        await page.GetByLabel("期限").FillAsync(date);
        await page.GetByLabel("時刻").FillAsync(time);
        await Save(page).ClickAsync();
        if (expected.StartsWith("2026"))
        {
            await Expect(Sheet(page)).ToBeHiddenAsync();
            Assert.Equal(expected, (string?)(await _app.Task(id))["dueAt"]);
            return;
        }
        await Expect(Sheet(page).GetByRole(AriaRole.Alert)).ToContainTextAsync(expected);
        Assert.Equal(1, (int)(await _app.Task(id))["version"]!);
    }

    /// <summary>移專案的輸入欄。</summary>
    static ILocator Project(IPage page, int id) => Card(page, id).GetByLabel("專案", new() { Exact = true });

    /// <summary>移專案的錯誤或比對說明。</summary>
    static ILocator Clash(IPage page, int id) => Card(page, id).GetByRole(AriaRole.Alert);

    /// <summary>收集修改待辦的請求內容，格式為「版本 專案 請求識別碼」。</summary>
    static List<string> Patches(IPage page)
    {
        var sent = new List<string>();
        page.Request += (_, request) =>
        {
            if (request.Method == "PATCH" && JsonNode.Parse(request.PostData!) is { } body)
                sent.Add($"{body["expectedVersion"]} {body["patch"]?["project"] ?? "移出"} {body["requestId"]}");
        };
        return sent;
    }

    /// <summary>在收件匣展開移專案並填入草稿，另一端再改掉專案，接著切回前景更新清單。</summary>
    async Task<IPage> Draft(int id, string draft, string theirs, int width = 390)
    {
        var page = await Login(width);
        await Tab(page, "收件匣").ClickAsync();
        await Quick(page, id, "移專案");
        await Project(page, id).FillAsync(draft);
        await _app.Patch(id, 1, new { project = theirs });
        await Return(page);
        await Expect(Row(page, id)).ToContainTextAsync(theirs);
        return page;
    }

    [Theory]
    [InlineData("家庭", 320)]
    [InlineData("", 390)]
    public async Task 移專案填寫期間被改過_以開啟時的版本送出並列出雙方_確認後才套用(string draft, int width)
    {
        var id = await _app.Add("買燈泡", new { project = "雜務" });
        var page = await Draft(id, draft, "採購", width);
        var sent = Patches(page);
        await Expect(Project(page, id)).ToHaveValueAsync(draft);
        await Act(Card(page, id), "移過去").ClickAsync();
        await Expect(Clash(page, id)).ToContainTextAsync("這筆剛被改過");
        await Expect(Clash(page, id)).ToContainTextAsync("採購");
        await Expect(Clash(page, id)).ToContainTextAsync(draft == "" ? "（空白）" : draft);
        await Expect(Project(page, id)).ToHaveValueAsync(draft);
        Assert.StartsWith($"1 {(draft == "" ? "移出" : draft)} ", Assert.Single(sent));
        Assert.Equal("Normal 採購 Inbox 2", await Brief(id));
        Assert.Equal(["chatgpt", "chatgpt"], (await _app.Events(id)).Select(e => (string)e!["client"]!));
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"), "比對畫面需要橫向捲動");

        await Act(Card(page, id), "仍要套用我的修改").ClickAsync();
        await Expect(Toast(page)).ToHaveTextAsync(draft == "" ? "已移出專案" : "已移到「家庭」");
        Assert.Equal(["1", "2"], sent.Select(s => s[..1]));
        Assert.Equal(draft == "" ? "Normal Inbox 3" : "Normal 家庭 Inbox 3", await Brief(id));
        Assert.Equal(3, (await _app.Events(id)).Count);
        await Expect(Card(page, id).Locator(".quick")).ToHaveCountAsync(0);
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 移專案比對期間再次被改_再次提示且不自動送出_取消後保留對方內容()
    {
        var id = await _app.Add("買燈泡", new { project = "雜務" });
        var page = await Draft(id, "家庭", "採購");
        var sent = Patches(page);
        await Act(Card(page, id), "移過去").ClickAsync();
        await Expect(Clash(page, id)).ToContainTextAsync("採購");
        await _app.Patch(id, 2, new { project = "倉庫" });
        await Return(page);
        await Expect(Row(page, id)).ToContainTextAsync("倉庫");
        await Expect(Clash(page, id)).ToContainTextAsync("採購"); // 背景更新不會換掉正在比對的內容
        await Act(Card(page, id), "仍要套用我的修改").ClickAsync();
        await Expect(Clash(page, id)).ToContainTextAsync("倉庫");
        await page.WaitForTimeoutAsync(200);
        Assert.Equal(["1", "2"], sent.Select(s => s[..1]));
        Assert.Equal("Normal 倉庫 Inbox 3", await Brief(id));
        await Act(Card(page, id), "保留目前內容").ClickAsync();
        await Expect(Card(page, id).Locator(".quick")).ToHaveCountAsync(0);
        await Expect(Card(page, id).Locator(".act")).ToBeFocusedAsync();
        Assert.Equal(3, (await _app.Events(id)).Count);
    }

    [Fact]
    public async Task 移專案填寫期間移出目前篩選_草稿留在清單上方_比對後可套用()
    {
        var id = await _app.Add("買燈泡", new { project = "雜務" });
        await _app.Add("其他", new { project = "雜務" });
        var page = await Login(320);
        await Tab(page, "收件匣").ClickAsync();
        await Quick(page, id, "移專案");
        await Project(page, id).FillAsync("家庭");
        await _app.SetStatus(id, 1, "Todo");
        await Return(page);
        await Expect(page.Locator(".stray")).ToContainTextAsync("買燈泡");
        await Expect(page.Locator(".stray")).ToContainTextAsync("已不在目前的清單上");
        await Expect(Project(page, id)).ToHaveValueAsync("家庭");
        await Expect(Project(page, id)).ToBeFocusedAsync();
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"), "草稿需要橫向捲動");
        await Act(Card(page, id), "移過去").ClickAsync();
        await Expect(Clash(page, id)).ToContainTextAsync(new Regex("狀態.*待辦"));
        await Act(Card(page, id), "仍要套用我的修改").ClickAsync();
        await Expect(Toast(page)).ToHaveTextAsync("已移到「家庭」");
        await Expect(page.Locator(".stray")).ToHaveCountAsync(0);
        await Expect(page.Locator("#top h1")).ToBeFocusedAsync();
        Assert.Equal("Normal 家庭 Todo 3", await Brief(id));
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 移專案沒收到回應_清單更新後再按一次只重送原請求()
    {
        var id = await _app.Add("買燈泡", new { project = "雜務" });
        var page = await Login();
        var sent = Patches(page);
        await Tab(page, "收件匣").ClickAsync();
        await Quick(page, id, "移專案");
        await Project(page, id).FillAsync("家庭");
        await Lose(page, $"**/api/tasks/{id}");
        await Act(Card(page, id), "移過去").ClickAsync();
        await Expect(Clash(page, id)).ToContainTextAsync("不確定有沒有改到");
        await Return(page);
        await Expect(Row(page, id)).ToContainTextAsync("家庭");
        await Act(Card(page, id), "移過去").ClickAsync();
        await Expect(Toast(page)).ToHaveTextAsync("已移到「家庭」");
        Assert.Equal(2, sent.Count);
        Assert.Equal(sent[0], sent[1]);
        Assert.Equal(2, (await _app.Events(id)).Count);
    }

    [Theory]
    [InlineData("遺失回應", "不確定有沒有改到")]
    [InlineData("限流", "請求過於頻繁")]
    public async Task 移專案比對後套用沒有成功_保留比對內容_再按一次只重送原請求(string cause, string message)
    {
        var id = await _app.Add("買燈泡", new { project = "雜務" });
        var page = await Draft(id, "家庭", "採購");
        var sent = Patches(page);
        await Act(Card(page, id), "移過去").ClickAsync();
        await Expect(Clash(page, id)).ToContainTextAsync("採購");
        if (cause == "遺失回應")
            await Lose(page, $"**/api/tasks/{id}");
        else
            await page.RouteAsync($"**/api/tasks/{id}", route => route.FulfillAsync(new()
            {
                Status = 429, ContentType = "application/json", Body = """{"code":"RATE_LIMITED","message":"請求過於頻繁，請於一分鐘後再試。"}""",
            }), new() { Times = 1 });
        await Act(Card(page, id), "仍要套用我的修改").ClickAsync();
        await Expect(Clash(page, id)).ToContainTextAsync(message);
        await Expect(Clash(page, id)).ToContainTextAsync("採購");
        await Act(Card(page, id), "仍要套用我的修改").ClickAsync();
        await Expect(Toast(page)).ToHaveTextAsync("已移到「家庭」");
        Assert.Equal(["1", "2", "2"], sent.Select(s => s[..1]));
        Assert.Equal(sent[1], sent[2]);
        Assert.Equal("Normal 家庭 Inbox 3", await Brief(id));
        Assert.Equal(3, (await _app.Events(id)).Count);
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 移專案送出後切換分頁且沒收到回應_說明原因並更新為實際結果()
    {
        var id = await _app.Add("買燈泡", new { project = "雜務", dueDate = "2026-12-22" });
        var page = await Login();
        await Tab(page, "收件匣").ClickAsync();
        await Quick(page, id, "移專案");
        await Project(page, id).FillAsync("家庭");
        var release = new TaskCompletionSource();
        await page.RouteAsync($"**/api/tasks/{id}", async route =>
        {
            await release.Task;
            await Reach(route);
            await route.AbortAsync();
        }, new() { Times = 1 });
        await Act(Card(page, id), "移過去").ClickAsync();
        await page.RunAndWaitForResponseAsync(() => Tab(page, "今天").ClickAsync(), "**/api/summary");
        await page.WaitForTimeoutAsync(300); // 先讓新分頁以舊內容畫完
        await Expect(Row(page, id)).ToContainTextAsync("雜務");
        release.SetResult();
        await Expect(Toast(page)).ToContainTextAsync("「買燈泡」的專案：不確定有沒有改到");
        await Expect(Row(page, id)).ToContainTextAsync("家庭");
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 移專案衝突後讀不到最新內容_保留草稿且不換用新版本()
    {
        var id = await _app.Add("買燈泡", new { project = "雜務" });
        var page = await Draft(id, "家庭", "採購");
        var sent = Patches(page);
        await page.RouteAsync($"**/api/tasks/{id}", route => route.Request.Method == "GET" ? route.AbortAsync() : route.ContinueAsync());
        await Act(Card(page, id), "移過去").ClickAsync();
        await Expect(Clash(page, id)).ToContainTextAsync("讀不到目前內容");
        await Expect(Act(Card(page, id), "仍要套用我的修改")).ToHaveCountAsync(0);
        await page.UnrouteAllAsync();
        await Act(Card(page, id), "移過去").ClickAsync();
        await Expect(Clash(page, id)).ToContainTextAsync("採購");
        Assert.Equal(["1", "1"], sent.Select(s => s[..1]));
        Assert.Equal("Normal 採購 Inbox 2", await Brief(id));
    }

    [Fact]
    public async Task 移專案送出後登出_較晚的結果不會出現在下一個帳號()
    {
        var id = await _app.Add("買燈泡", new { project = "雜務" });
        var page = await Draft(id, "機密專案", "採購");
        var (reached, release) = (new TaskCompletionSource(), new TaskCompletionSource());
        await page.RouteAsync($"**/api/tasks/{id}", async route =>
        {
            var response = await Reach(route);
            reached.SetResult();
            await release.Task;
            await route.FulfillAsync(new() { Response = response });
        }, new() { Times = 1 });
        await Act(Card(page, id), "移過去").ClickAsync();
        await reached.Task;
        await _app.Remove("phone");
        await Return(page);
        await Expect(page.GetByLabel("Token")).ToBeVisibleAsync();
        await page.GetByLabel("Token").FillAsync(TestApp.Viewer.Token);
        await Button(page, "登入").ClickAsync();
        await Tab(page, "收件匣").ClickAsync();
        await Expect(Row(page, id)).ToBeVisibleAsync();
        var late = page.WaitForResponseAsync(r => r.Request.Method == "PATCH");
        release.SetResult();
        await late;
        await page.WaitForTimeoutAsync(300);
        Assert.DoesNotContain("機密專案", await page.ContentAsync());
        await Expect(Card(page, id).Locator(".quick")).ToHaveCountAsync(0);
        await Expect(Row(page, id)).ToBeVisibleAsync();
        Assert.Empty(_errors);
    }
}
