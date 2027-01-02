using System.Net;
using Microsoft.Playwright;
using NextCueX.Core;
using static Microsoft.Playwright.Assertions;

namespace NextCueX.Tests;

/// <summary>後台的憑證日期、提示、輪替指引與備註。</summary>
public sealed partial class AdminPageTests
{
    // 側欄的操作按鈕，以及對話框中的 token 與期限欄位。
    static ILocator SideButton(IPage page, string name) => Side(page).GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
    static ILocator TokenField(IPage page) => Dialog(page).GetByLabel("Token", new() { Exact = true });
    static ILocator ExpiryField(IPage page) => Dialog(page).GetByLabel("到期時間（台北時間");

    [Theory]
    [InlineData(320)]
    [InlineData(1280)]
    public async Task 清單與詳情標示到期_即將到期_閒置與日期_停用時不催促(int width)
    {
        foreach (var (name, expiresAt) in new[] { ("過期", "2026-12-23T09:00+08:00"), ("快到期", "2027-02-04T09:00+08:00"), ("正常", "2027-02-04T09:01+08:00"), ("停用中", "2027-02-04T09:00+08:00") })
            await _app.Manage(c => c.CreateAsync(new(TestApp.NewId(), name, ClientAuth.Bearer, ExpiresAt: expiresAt), default));
        _app.Execute("UPDATE Clients SET LastAccessAtUtc='2026-12-29T01:00:00Z' WHERE Name IN ('快到期','停用中')"); // 滿 30 天
        _app.Execute("UPDATE Clients SET LastAccessAtUtc='2026-12-29T01:00:01Z' WHERE Name='正常'");
        _app.Execute("UPDATE Clients SET Enabled=0 WHERE Name='停用中'");
        _app.Clock.Now = DateTimeOffset.Parse("2027-01-28T09:00:00+08:00");
        var page = await Login(width);

        async Task Shows(string name, string[] present, string[] absent, params string[] facts)
        {
            foreach (var hint in present)
                await Expect(Row(page, name)).ToContainTextAsync(hint);
            foreach (var hint in absent)
                await Expect(Row(page, name)).Not.ToContainTextAsync(hint);
            await Row(page, name).ClickAsync();
            var details = width < 990 ? Dialog(page) : Side(page);
            foreach (var fact in facts)
                await Expect(details).ToContainTextAsync(fact);
            await FitsWidth(page);
            if (width < 990)
            {
                Assert.Equal(0, await Dialog(page).EvaluateAsync<double>("dialog => dialog.scrollTop")); // 從頭開始，提示不可被捲走
                await InDialog(page, "關閉").ClickAsync();
            }
        }
        await Shows("過期", ["啟用中", "已到期", "尚未存取"], ["即將到期", "閒置"], "首次建立2026/12/22 09:00:00", "最近輪替尚未輪替", "到期時間2026/12/23 09:00:00", "須重設才能恢復存取");
        await Shows("快到期", ["即將到期", "閒置"], ["已到期"], "到期時間2027/2/4 09:00:00", "請安排時間重設", "不會自動撤銷");
        await Shows("正常", ["啟用中"], ["已到期", "即將到期", "閒置"]);
        await Shows("停用中", ["已停用"], ["已到期", "即將到期", "閒置"], "到期時間2027/2/4 09:00:00");
        await Shows("chatgpt", ["尚未存取"], ["已到期", "即將到期", "閒置"], "首次建立未知", "最近輪替未知", "到期時間無期限", "用途未填寫");
        Assert.Empty(_errors);
    }

    [Theory]
    [InlineData(320, "Asia/Taipei")]
    [InlineData(1280, "America/New_York")] // 瀏覽器在其他時區時，輸入仍是台北時間
    public async Task 輪替前說明步驟與新期限_可取消_確認後舊值失效且依台北時間到期(int width, string zone)
    {
        var page = await Login(width, zone: zone);
        async Task Start()
        {
            if (width < 990)
                await Row(page, "chatgpt").ClickAsync();
            await (width < 990 ? InDialog(page, "重設 Token") : SideButton(page, "重設 Token")).ClickAsync();
        }
        await Start();
        foreach (var text in new[] { "立即失效", "只顯示一次", "測試連線", "再重設一次", "新 Token 沒有期限" })
            await Expect(Dialog(page)).ToContainTextAsync(text);
        await Expect(Dialog(page).GetByRole(AriaRole.Heading)).ToBeFocusedAsync(); // 停在標題，按 Enter 不會重設
        await ExpiryField(page).FillAsync("2026-12-30T18:00");
        await Expect(Dialog(page)).ToContainTextAsync("新 Token 將於 2026/12/30 18:00:00 到期");
        await FitsWidth(page);
        await InDialog(page, "取消").ClickAsync();
        Assert.Equal(HttpStatusCode.OK, await Access(TestApp.ChatGpt.Token));

        await Start();
        await ExpiryField(page).FillAsync("2026-12-22T08:59");
        await InDialog(page, "重設 Token").ClickAsync();
        await Expect(ExpiryField(page)).ToBeFocusedAsync();
        await Expect(ExpiryField(page)).ToHaveAccessibleDescriptionAsync("到期時間須晚於現在。");
        await ExpiryField(page).PressAsync("Enter"); // 在欄位按 Enter 不可直接重設
        Assert.Equal(HttpStatusCode.OK, await Access(TestApp.ChatGpt.Token));

        await ExpiryField(page).FillAsync("2026-12-30T18:00");
        await InDialog(page, "重設 Token").ClickAsync();
        var token = await TokenField(page).InputValueAsync();
        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.OK), (await Access(TestApp.ChatGpt.Token), await Access(token)));
        await InDialog(page, "我已保存").ClickAsync();
        Assert.DoesNotContain(token, await page.ContentAsync());
        Assert.Equal("2026-12-22T01:00:00Z 2026-12-30T10:00:00Z", _app.Sql<string>("SELECT RotatedAtUtc || ' ' || ExpiresAtUtc FROM Clients WHERE Name='chatgpt'"));
        Assert.Equal(1, _app.Sql<int>("SELECT COUNT(*) FROM AuditEntries WHERE Action='ResetToken' AND Result='OK'"));
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 矮螢幕開啟重設時_失效警告在畫面內()
    {
        var page = await Login(320, height: 480);
        await Row(page, "chatgpt").ClickAsync();
        await InDialog(page, "重設 Token").ClickAsync();
        await Expect(Dialog(page).GetByText("立即失效")).ToBeInViewportAsync();
        Assert.Equal(0, await Dialog(page).EvaluateAsync<double>("dialog => dialog.scrollTop"));
    }

    [Fact]
    public async Task 重設的回應遺失後改期限再送_說明舊_Token_可能已失效()
    {
        var page = await Login();
        await SideButton(page, "重設 Token").ClickAsync();
        await page.RouteAsync("**/token", async route =>
        {
            await route.FetchAsync(new() { Url = route.Request.Url.Replace(TestApp.PageHost, "127.0.0.1"), Headers = Merge(await route.Request.AllHeadersAsync(), new Uri(_app.AdminUrl).Authority) });
            await route.AbortAsync();
        });
        await InDialog(page, "重設 Token").ClickAsync();
        await Expect(Dialog(page).GetByRole(AriaRole.Alert).Last).ToContainTextAsync("連不到服務");
        await page.UnrouteAsync("**/token");
        await ExpiryField(page).FillAsync("2026-12-30T18:00");
        await InDialog(page, "重設 Token").ClickAsync();
        await Expect(Status(page).First).ToContainTextAsync("舊 Token 可能已經失效，請核對「最近輪替」");
        Assert.Equal(HttpStatusCode.Unauthorized, await Access(TestApp.ChatGpt.Token));
    }

    [Fact]
    public async Task 啟用已到期的_Client_時說明仍須重設_失敗的操作以中文記錄()
    {
        var created = await _app.Manage(c => c.CreateAsync(new("r1", "過期", ClientAuth.Bearer, ExpiresAt: "2026-12-22T09:01+08:00"), default));
        await _app.Manage(c => c.SetEnabledAsync(created.Client.Id, new("r2", 1, false), default));
        foreach (var command in new CreateClient[] { new("r3", "a", ClientAuth.Bearer, ExpiresAt: "2026-12-22T08:00+08:00"), new("r4", "a", ClientAuth.Bearer, Purpose: new('字', 101)), new("r5", "a", ClientAuth.Bearer, Device: new('字', 101)) })
            await Assert.ThrowsAsync<TodoException>(() => _app.Manage(c => c.CreateAsync(command, default)));
        _app.Clock.Now = _app.Clock.Now.AddMinutes(1);
        var page = await Login();
        await Row(page, "過期").ClickAsync();
        await SideButton(page, "啟用").ClickAsync();
        await Expect(Dialog(page)).ToContainTextAsync("Token 已到期，啟用後仍須重設");
        await Expect(Dialog(page)).Not.ToContainTextAsync("沿用原本的憑證");
        await InDialog(page, "取消").ClickAsync();
        await Link(page, "操作紀錄").ClickAsync();
        foreach (var text in new[] { "到期時間不晚於現在", "用途過長", "裝置備註過長" })
            await Expect(page.Locator("main")).ToContainTextAsync(text);
        await Expect(page.Locator("main")).Not.ToContainTextAsync("CLIENT_");
    }

    [Fact]
    public async Task 到期時間只填一半時不會當成無期限送出()
    {
        var page = await Login();
        await SideButton(page, "重設 Token").ClickAsync();
        await ExpiryField(page).FocusAsync();
        await page.Keyboard.TypeAsync("2026");
        Assert.True(await ExpiryField(page).EvaluateAsync<bool>("input => input.validity.badInput"));
        await ExpiryField(page).FillAsync("2026-12-30T18:00");
        await ExpiryField(page).PressAsync("Delete"); // 清掉其中一段
        await Expect(Dialog(page)).ToContainTextAsync("請填寫完整的日期與時間");
        await Expect(Dialog(page)).Not.ToContainTextAsync("新 Token 沒有期限");
        await InDialog(page, "重設 Token").ClickAsync();
        await Expect(ExpiryField(page)).ToBeFocusedAsync();
        await Expect(InDialog(page, "重設 Token")).ToBeEnabledAsync();
        Assert.Equal(HttpStatusCode.OK, await Access(TestApp.ChatGpt.Token));
    }

    [Theory]
    [InlineData(320)]
    [InlineData(1280)]
    public async Task 重設後清單無法更新時_仍可保存只顯示一次的_Token(int width)
    {
        var page = await Login(width);
        if (width < 990)
            await Row(page, "chatgpt").ClickAsync();
        await (width < 990 ? InDialog(page, "重設 Token") : SideButton(page, "重設 Token")).ClickAsync();
        await page.RouteAsync("**/admin/api/clients", route => route.AbortAsync());
        await InDialog(page, "重設 Token").ClickAsync();
        await Expect(Status(page).First).ToContainTextAsync("清單無法更新");
        var token = await TokenField(page).InputValueAsync();
        Assert.Equal(HttpStatusCode.OK, await Access(token));
        await InDialog(page, "我已保存").ClickAsync();
        await Expect(Dialog(page)).ToBeHiddenAsync();
        Assert.DoesNotContain(token, await page.ContentAsync());
    }

    [Theory]
    [InlineData(320)]
    [InlineData(1280)]
    public async Task 新增時可填期限與備註_備註原樣顯示為文字_編輯可清空且不改變憑證(int width)
    {
        const string Markup = "<img src=x onerror=alert(1)> & \"每日\"";
        var page = await Login(width);
        ILocator Details() => width < 990 ? Dialog(page) : Side(page);
        await Button(page, "新增 Client").ClickAsync();
        await Expect(Dialog(page)).ToContainTextAsync("請勿填寫密碼、Token 或敏感個資");
        await Dialog(page).GetByLabel("Client 名稱").FillAsync("平板");
        await ExpiryField(page).FillAsync("2026-12-22T09:00");
        await InDialog(page, "建立 Client").ClickAsync();
        await Expect(ExpiryField(page)).ToHaveAccessibleDescriptionAsync("到期時間須晚於現在。");
        await ExpiryField(page).FillAsync("2027-01-31T00:00");
        await Dialog(page).GetByLabel("用途").FillAsync(new string('字', 101));
        await InDialog(page, "建立 Client").ClickAsync();
        await Expect(Dialog(page).GetByLabel("用途")).ToHaveAccessibleDescriptionAsync("最多 100 字。");
        await Dialog(page).GetByLabel("用途").FillAsync(Markup);
        await Dialog(page).GetByLabel("裝置").FillAsync("客廳");
        await FitsWidth(page);
        await InDialog(page, "建立 Client").ClickAsync();
        var token = await TokenField(page).InputValueAsync();
        await InDialog(page, "我已保存").ClickAsync();

        await page.ReloadAsync();
        await Row(page, "平板").ClickAsync();
        await Expect(Details()).ToContainTextAsync($"用途{Markup}");
        await Expect(Details()).ToContainTextAsync("裝置客廳");
        await Expect(Details()).ToContainTextAsync("到期時間2027/1/31 00:00:00");
        await Expect(page.Locator("img")).ToHaveCountAsync(0);
        Assert.Equal(0, await page.EvaluateAsync<int>("Object.values({ ...localStorage, ...sessionStorage }).filter(text => text.includes('每日')).length"));

        await Details().GetByRole(AriaRole.Button, new() { Name = "編輯" }).ClickAsync();
        await Expect(ExpiryField(page)).ToHaveCountAsync(0); // 期限只能隨重設更換
        await Expect(Dialog(page).GetByLabel("用途")).ToHaveValueAsync(Markup);
        await Dialog(page).GetByLabel("用途").FillAsync("");
        await InDialog(page, "儲存變更").ClickAsync();
        await Expect(Status(page).First).ToContainTextAsync("已更新「平板」");
        Assert.Equal("- 客廳 2027-01-30T16:00:00Z", _app.Sql<string>("SELECT ifnull(Purpose,'-') || ' ' || Device || ' ' || ExpiresAtUtc FROM Clients WHERE Name='平板'"));
        Assert.Equal(HttpStatusCode.OK, await Access(token));
        await Link(page, "操作紀錄").ClickAsync();
        await Expect(page.Locator("main")).ToContainTextAsync("用途已更新");
        Assert.DoesNotContain("每日", await page.ContentAsync());
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task 登入_Client_可填備註_但沒有期限與輪替欄位()
    {
        _app.Settings = [.. _app.Settings, ("NextCueX:CloudflareTeam", FakeCloudflare.Team)];
        _app.Restart();
        var page = await Login();
        await Button(page, "新增 Client").ClickAsync();
        await ExpiryField(page).FillAsync("2027-01-31T00:00"); // 切換後不可殘留送出
        await Dialog(page).GetByLabel("驗證方式").SelectOptionAsync("Cloudflare Access");
        await Expect(ExpiryField(page)).ToBeHiddenAsync();
        await Dialog(page).GetByLabel("Client 名稱").FillAsync("遠端");
        await Dialog(page).GetByLabel("Application AUD").FillAsync(FakeCloudflare.Audience);
        await Dialog(page).GetByLabel("允許的信箱").FillAsync(FakeCloudflare.Email);
        await Dialog(page).GetByLabel("裝置").FillAsync("手機 App");
        await InDialog(page, "建立 Client").ClickAsync();
        await Expect(Side(page)).ToContainTextAsync("裝置手機 App");
        foreach (var text in new[] { "首次建立", "最近輪替", "到期時間", "重設 Token" })
            await Expect(Side(page)).Not.ToContainTextAsync(text);
        Assert.Empty(_errors);
    }
}
