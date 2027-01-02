using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NextCueX.Core;
using NextCueX.Host;
using NextCueX.Infrastructure;

namespace NextCueX.Tests;

/// <summary>Client 異動後，下一次請求即依資料庫授權，不需重新啟動。</summary>
public class ClientServiceTests
{
    static readonly TestClient Remote = new("chatgpt-remote", "", Audience: FakeCloudflare.Audience);

    static Task<HttpResponseMessage> Read(HttpClient http) => http.GetAsync("/api/tasks");

    /// <summary>核對讀取的狀態碼。</summary>
    static async Task Expect(HttpStatusCode status, HttpClient http) => Assert.Equal(status, (await Read(http)).StatusCode);

    static Task<ClientResult> Create(TestApp app, CreateClient command) => app.Manage(clients => clients.CreateAsync(command, default));

    /// <summary>以最新版本修改指定名稱的 Client。</summary>
    static async Task<ClientResult> Update(TestApp app, string name, string? rename = null, ClientAccess? access = null, string? audience = null, string? email = null)
    {
        var client = await app.Client(name);
        return await app.Manage(clients => clients.UpdateAsync(client.Id, new(TestApp.NewId(), client.Version, rename, access, audience, email), default));
    }

    /// <summary>啟用或停用指定名稱的 Client。</summary>
    static async Task SetEnabled(TestApp app, string name, bool enabled)
    {
        var client = await app.Client(name);
        await app.Manage(clients => clients.SetEnabledAsync(client.Id, new(TestApp.NewId(), client.Version, enabled), default));
    }

    [Fact]
    public async Task 首個與最後一個登入_Client_都不需重新啟動()
    {
        using var app = new TestApp { Settings = [("NextCueX:CloudflareTeam", FakeCloudflare.Team)] };
        app.Restart();
        var remote = app.ViaCloudflare(app.Cloudflare.Sign());
        await Expect(HttpStatusCode.Unauthorized, remote);
        var created = await Create(app, new("r1", "ChatGPT 遠端", ClientAuth.Cloudflare, null, FakeCloudflare.Audience, FakeCloudflare.Email));
        Assert.Null(created.Token);
        await Expect(HttpStatusCode.OK, remote);
        await app.Create("唯讀不可寫", expect: HttpStatusCode.Forbidden, http: remote);
        await app.Remove("ChatGPT 遠端");
        await Expect(HttpStatusCode.Unauthorized, remote);
        await Expect(HttpStatusCode.OK, app.Http);
    }

    [Fact]
    public async Task 更換_AUD_或信箱後舊配對失效_只有完整通過驗證的新配對可用()
    {
        using var app = new TestApp(Remote);
        await Update(app, "chatgpt-remote", audience: "aud-new");
        await Expect(HttpStatusCode.Unauthorized, app.ViaCloudflare(app.Cloudflare.Sign()));
        await Expect(HttpStatusCode.OK, app.ViaCloudflare(app.Cloudflare.Sign("aud-new")));

        await Update(app, "chatgpt-remote", email: "new@example.com");
        await Expect(HttpStatusCode.Unauthorized, app.ViaCloudflare(app.Cloudflare.Sign("aud-new")));
        await Expect(HttpStatusCode.OK, app.ViaCloudflare(app.Cloudflare.Sign("aud-new", p => p["email"] = "New@example.com")));

        using var otherKey = System.Security.Cryptography.RSA.Create(2048);
        await Expect(HttpStatusCode.Unauthorized, app.ViaCloudflare(app.Cloudflare.Sign("aud-new", p => p["email"] = "new@example.com", otherKey)));
        await Expect(HttpStatusCode.Unauthorized, app.ViaCloudflare(app.Cloudflare.Sign("aud-new", p =>
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            (p["email"], p["iat"], p["nbf"], p["exp"]) = ("new@example.com", now - 1020, now - 1020, now - 120);
        })));
    }

    [Fact]
    public async Task AUD_與信箱須屬於同一個啟用中的_Client()
    {
        using var app = new TestApp(Remote);
        await Create(app, new("r1", "家人", ClientAuth.Cloudflare, ClientAccess.ReadWrite, "aud-family", "family@example.com"));
        await Expect(HttpStatusCode.Unauthorized, app.ViaCloudflare(app.Cloudflare.Sign("aud-family")));
        await Expect(HttpStatusCode.Unauthorized, app.ViaCloudflare(app.Cloudflare.Sign(change: p => p["email"] = "family@example.com")));
        await SetEnabled(app, "chatgpt-remote", false);
        await Expect(HttpStatusCode.Unauthorized, app.ViaCloudflare(app.Cloudflare.Sign()));
        await Expect(HttpStatusCode.OK, app.ViaCloudflare(app.Cloudflare.Sign("aud-family", p => p["email"] = "family@example.com")));
    }

    [Fact]
    public async Task 有啟用中的登入_Client_但缺少團隊設定時拒絕啟動()
    {
        using var app = new TestApp(Remote);
        Assert.Contains("NextCueX:CloudflareTeam", Assert.ThrowsAny<InvalidOperationException>(app.RestartWithoutClients).Message);
        app.Settings = [("NextCueX:CloudflareTeam", FakeCloudflare.Team)];
        app.RestartWithoutClients();
        await SetEnabled(app, "chatgpt-remote", false);
        app.Settings = [];
        app.RestartWithoutClients();
    }

    [Fact]
    public async Task 改權_停用_啟用_改名依序生效_歷程保留原名_不影響其他_Client()
    {
        using var app = new TestApp();
        var id = await app.Add("繳費");
        await Update(app, "chatgpt", access: ClientAccess.ReadOnly);
        await Expect(HttpStatusCode.OK, app.Http);
        await app.Create("不可寫", expect: HttpStatusCode.Forbidden);
        await using (var mcp = await app.Mcp())
            Assert.DoesNotContain(await mcp.ListToolsAsync(), tool => tool.Name == "create_task");

        await SetEnabled(app, "chatgpt", false);
        await Expect(HttpStatusCode.Unauthorized, app.Http);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Http.PostAsync("/mcp", null)).StatusCode);
        app.Restart();
        await Expect(HttpStatusCode.Unauthorized, app.Http);

        await SetEnabled(app, "chatgpt", true);
        await Expect(HttpStatusCode.OK, app.Http);
        await app.Create("仍為唯讀", expect: HttpStatusCode.Forbidden);

        await Update(app, "chatgpt", rename: "ChatGPT 手機", access: ClientAccess.ReadWrite);
        await app.Patch(id, 1, new { notes = "x" });
        await app.Patch(id, 2, new { notes = "y" }, http: app.As(TestApp.Claude));
        await app.Remove("ChatGPT 手機");
        var events = await app.Send(HttpMethod.Get, $"/api/tasks/{id}/events", http: app.As(TestApp.Claude));
        Assert.Equal(["chatgpt", "ChatGPT 手機", "claude"], events["events"]!.AsArray().Select(e => (string?)e!["client"]));
    }

    [Fact]
    public async Task 只有通過授權的請求更新最近存取時間()
    {
        using var app = new TestApp();
        var created = await Create(app, new("r1", "每日摘要", ClientAuth.Bearer));
        Assert.Null(created.Client.LastAccessAtUtc);
        var http = app.WithToken(created.Token);
        await app.Create("唯讀不可寫", expect: HttpStatusCode.Forbidden, http: http);
        await http.GetAsync("/health");
        await http.GetAsync("/不存在");
        Assert.Null((await app.Client("每日摘要")).LastAccessAtUtc);

        app.Clock.Now = app.Clock.Now.AddMinutes(5);
        await Expect(HttpStatusCode.OK, http);
        Assert.Equal(new DateTime(2026, 12, 22, 1, 5, 0, DateTimeKind.Utc), (await app.Client("每日摘要")).LastAccessAtUtc);
        await SetEnabled(app, "每日摘要", false);
        app.Clock.Now = app.Clock.Now.AddMinutes(5);
        await Expect(HttpStatusCode.Unauthorized, http);
        var client = await app.Client("每日摘要");
        Assert.Equal(new DateTime(2026, 12, 22, 1, 5, 0, DateTimeKind.Utc), client.LastAccessAtUtc);
        Assert.Equal(2, client.Version);

        await SetEnabled(app, "每日摘要", true);
        await using (await TestApp.Mcp(http))
            Assert.Equal(new DateTime(2026, 12, 22, 1, 10, 0, DateTimeKind.Utc), (await app.Client("每日摘要")).LastAccessAtUtc);
    }

    [Fact]
    public async Task 統計與清單一致_可寫入只計啟用中的()
    {
        using var app = new TestApp();
        await SetEnabled(app, "claude", false);
        var list = await app.Manage(clients => clients.ListAsync(default));
        Assert.Equal((3, 2, 1, 1), (list.Total, list.Enabled, list.Disabled, list.Writable));
        Assert.Equal(["chatgpt", "claude", "viewer"], list.Items.Select(c => c.Name));
    }

    [Fact]
    public async Task Token_只在首次成功時回傳_重送不重新產生也不留存明文()
    {
        using var app = new TestApp();
        var command = new CreateClient("r1", "手機", ClientAuth.Bearer, ClientAccess.ReadWrite);
        var first = await Create(app, command);
        await Expect(HttpStatusCode.OK, app.WithToken(first.Token));
        var again = await Create(app, command);
        Assert.Null(again.Token);
        Assert.Equal(first.Client, again.Client);
        await Expect(HttpStatusCode.OK, app.WithToken(first.Token));

        var reset = await app.Manage(clients => clients.ResetTokenAsync(first.Client.Id, new("r2", 1), default));
        Assert.Null((await app.Manage(clients => clients.ResetTokenAsync(first.Client.Id, new("r2", 1), default))).Token);
        await Expect(HttpStatusCode.Unauthorized, app.WithToken(first.Token));
        await Expect(HttpStatusCode.OK, app.WithToken(reset.Token));

        var stored = app.Sql<string>("SELECT group_concat(ResponseJson) FROM AdminRequests") + app.Sql<string>("SELECT group_concat(Action || Target || ifnull(Detail,'')) FROM AuditEntries");
        foreach (var token in new[] { first.Token!, reset.Token! })
        {
            Assert.DoesNotContain(token, stored);
            Assert.DoesNotContain(token, app.Logs.Text);
        }
        Assert.Equal(4, app.Sql<int>("SELECT COUNT(*) FROM Clients"));
    }

    [Fact]
    public async Task 停用中重設_Token_不會恢復存取_登入_Client_不可重設()
    {
        using var app = new TestApp(TestApp.ChatGpt, Remote);
        await SetEnabled(app, "chatgpt", false);
        var client = await app.Client("chatgpt");
        var reset = await app.Manage(clients => clients.ResetTokenAsync(client.Id, new("r1", client.Version), default));
        Assert.False(reset.Client.Enabled);
        await Expect(HttpStatusCode.Unauthorized, app.WithToken(reset.Token));

        var remote = await app.Client("chatgpt-remote");
        var error = await Assert.ThrowsAsync<TodoException>(() => app.Manage(clients => clients.ResetTokenAsync(remote.Id, new("r2", remote.Version), default)));
        Assert.Equal("CLIENT_AUTH_INVALID", error.Code);
    }

    [Fact]
    public async Task 舊版本回版本衝突_成功後重送則回原結果()
    {
        using var app = new TestApp();
        var id = (await app.Client("claude")).Id;
        var command = new UpdateClient("r1", 1, "Claude", ClientAccess.ReadOnly);
        var first = await app.Manage(clients => clients.UpdateAsync(id, command, default));
        Assert.Equal(first, await app.Manage(clients => clients.UpdateAsync(id, command, default)));
        foreach (var stale in new Func<ClientService, Task<ClientResult>>[]
        {
            c => c.UpdateAsync(id, new("r2", 1, "其他名稱"), default),
            c => c.SetEnabledAsync(id, new("r3", 1, false), default),
            c => c.ResetTokenAsync(id, new("r4", 1), default),
            c => c.DeleteAsync(id, new("r5", 1), default),
        })
        {
            var error = await Assert.ThrowsAsync<TodoException>(() => app.Manage(stale));
            Assert.Equal((TodoErrorKind.Conflict, "VERSION_CONFLICT"), (error.Kind, error.Code));
        }
        var current = await app.Client("Claude");
        Assert.Equal((first.Client.Version, first.Client.Name, first.Client.Access, first.Client.Enabled), (current.Version, current.Name, current.Access, current.Enabled));
        await Expect(HttpStatusCode.OK, app.As(TestApp.Claude));
        var reused = await Assert.ThrowsAsync<TodoException>(() => app.Manage(c => c.UpdateAsync(id, new("r1", 2, "其他名稱"), default)));
        Assert.Equal("REQUEST_ID_REUSED", reused.Code);
    }

    [Fact]
    public async Task 管理請求與待辦請求可使用相同識別碼()
    {
        using var app = new TestApp();
        await app.Create("繳費", requestId: "same");
        await Create(app, new("same", "手機", ClientAuth.Bearer));
        await app.Create("繳費", requestId: "same");
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM Tasks"));
    }

    [Fact]
    public async Task 成功的異動記錄對象與前後值_失敗只記錄代碼且不留部分變更()
    {
        using var app = new TestApp(TestApp.ChatGpt, Remote);
        await Update(app, "chatgpt", rename: "手機", access: ClientAccess.ReadOnly);
        await Update(app, "chatgpt-remote", audience: "aud-new", email: "new@example.com");
        await Assert.ThrowsAsync<TodoException>(() => Create(app, new("r1", "手機", ClientAuth.Bearer)));
        await Assert.ThrowsAsync<TodoException>(() => Update(app, "手機", rename: "system"));
        await app.Remove("手機");

        var entries = await app.Manage(clients => clients.ListAuditAsync(null, 5, default));
        Assert.Equal(
        [
            "DeleteClient|手機||OK",
            "UpdateClient|手機||CLIENT_NAME_INVALID",
            "CreateClient|||CLIENT_NAME_TAKEN",
            "UpdateClient|chatgpt-remote|AUD 已更換；信箱已更換|OK",
            "UpdateClient|手機|名稱 chatgpt → 手機；權限 讀寫 → 唯讀|OK",
        ], entries.Select(e => $"{e.Action}|{e.Target}|{e.Detail}|{e.Result}"));
        Assert.Equal(["ImportClients"], (await app.Manage(clients => clients.ListAuditAsync(entries[^1].Id, 5, default))).Select(e => $"{e.Action}"));
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM Clients"));
        Assert.Equal(3, app.Sql<int>("SELECT COUNT(*) FROM AdminRequests"));
    }

    [Fact]
    public async Task 並行讀寫時記錄存取時間不影響待辦與提醒投遞()
    {
        using var app = TestApp.WithReminders();
        var id = await app.Add("繳費");
        await app.Send(HttpMethod.Post, "/api/reminders", new { requestId = "n1", taskId = id, remindAt = "2026-12-22T09:01:00+08:00" }, HttpStatusCode.Created);
        app.Clock.Now = app.Clock.Now.AddMinutes(2);
        var reads = Enumerable.Range(0, 60).Select(i => Read(app.As(i % 2 == 0 ? TestApp.Claude : TestApp.Viewer))).ToArray();
        var writes = Enumerable.Range(0, 20).Select(i => app.Create($"並行 {i}")).ToArray();
        await app.Dispatch();
        await Task.WhenAll(writes);
        Assert.All(await Task.WhenAll(reads), response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.Equal(21, app.Sql<int>("SELECT COUNT(*) FROM Tasks"));
        Assert.Equal("Sent", app.Sql<string>("SELECT Status FROM Reminders"));
        Assert.Equal(3, app.Sql<int>("SELECT COUNT(*) FROM Clients WHERE LastAccessAtUtc='2026-12-22T01:02:00Z'"));
    }

    [Fact]
    public async Task 未設定團隊時不可啟用登入_Client_重新啟動不受影響()
    {
        using var app = new TestApp(TestApp.ChatGpt, Remote);
        await SetEnabled(app, "chatgpt-remote", false);
        app.Settings = [.. app.Settings.Where(s => s.Key != "NextCueX:CloudflareTeam")];
        app.Restart();
        Assert.Equal("CLOUDFLARE_TEAM_MISSING", (await Assert.ThrowsAsync<TodoException>(() => SetEnabled(app, "chatgpt-remote", true))).Code);
        app.Restart();
        await Expect(HttpStatusCode.OK, app.Http);
    }

    [Fact]
    public async Task 同一秒已記錄存取後_並行讀取不等待其他寫入()
    {
        using var app = new TestApp();
        await using var mcp = await TestApp.Mcp(app.Http);
        await Expect(HttpStatusCode.OK, app.Http);
        using var writer = app.Hold();
        using var transaction = writer.BeginTransaction(); // 立即取得寫入鎖，直到測試結束
        var reads = Enumerable.Range(0, 10).Select(_ => Read(app.Http)).ToArray();
        var tool = mcp.CallToolAsync("list_tasks").AsTask();
        await Task.WhenAll([.. reads, tool]).WaitAsync(TimeSpan.FromSeconds(10)); // 搶鎖的請求會等 30 秒
        Assert.All(await Task.WhenAll(reads), response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.NotEqual(true, (await tool).IsError);
        Assert.Equal(new DateTime(2026, 12, 22, 1, 0, 0, DateTimeKind.Utc), (await app.Client("chatgpt")).LastAccessAtUtc);
        Assert.DoesNotContain("無法更新最近存取時間", app.Logs.Text);
    }

    [Fact]
    public async Task 該秒尚未記錄時_同時到達的請求只有一個負責更新()
    {
        using var app = new TestApp();
        using var writer = app.Hold();
        using var transaction = writer.BeginTransaction();
        var reads = Enumerable.Range(0, 10).Select(_ => Read(app.Http)).ToArray();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var done = 0;
        await foreach (var _ in Task.WhenEach(reads).WithCancellation(limit.Token))
            if (++done == 9)
                break;
        _ = Assert.Single(reads, read => !read.IsCompleted); // 只有負責更新的請求在等寫入鎖
        transaction.Rollback();
        Assert.All(await Task.WhenAll(reads), response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.Equal(new DateTime(2026, 12, 22, 1, 0, 0, DateTimeKind.Utc), (await app.Client("chatgpt")).LastAccessAtUtc);
    }

    [Fact]
    public async Task 各_Client_與各秒分別記錄最近存取時間()
    {
        using var app = new TestApp();
        var (first, next) = (new DateTime(2026, 12, 22, 1, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 22, 1, 0, 1, DateTimeKind.Utc));
        await Expect(HttpStatusCode.OK, app.Http);
        await Expect(HttpStatusCode.OK, app.As(TestApp.Claude));
        Assert.Equal((first, first), ((await app.Client("chatgpt")).LastAccessAtUtc, (await app.Client("claude")).LastAccessAtUtc));
        app.Clock.Now = app.Clock.Now.AddSeconds(1);
        await Expect(HttpStatusCode.OK, app.Http);
        Assert.Equal((next, first), ((await app.Client("chatgpt")).LastAccessAtUtc, (await app.Client("claude")).LastAccessAtUtc));
    }

    [Fact]
    public async Task 剛存取過的_Client_在同一秒撤銷_仍立即拒絕且不更新時間()
    {
        using var app = new TestApp();
        var created = await Create(app, new("r1", "平板", ClientAuth.Bearer));
        var tablet = app.WithToken(created.Token);
        foreach (var (http, name, revoke) in new (HttpClient, string, Func<Task>)[]
        {
            (app.As(TestApp.Claude), "claude", () => SetEnabled(app, "claude", false)),
            (tablet, "平板", async () => await app.Manage(clients => clients.ResetTokenAsync(created.Client.Id, new(TestApp.NewId(), created.Client.Version), default))),
        })
        {
            await Expect(HttpStatusCode.OK, http);
            var before = (await app.Client(name)).LastAccessAtUtc;
            Assert.NotNull(before);
            await revoke();
            await Expect(HttpStatusCode.Unauthorized, http);
            app.Clock.Now = app.Clock.Now.AddSeconds(1); // 同一秒本來就不會再更新，換到下一秒才能確認被拒絕的請求沒有記錄
            await Expect(HttpStatusCode.Unauthorized, http);
            Assert.Equal(before, (await app.Client(name)).LastAccessAtUtc);
        }
        await Expect(HttpStatusCode.OK, app.As(TestApp.Viewer));
        await app.Remove("viewer");
        await Expect(HttpStatusCode.Unauthorized, app.As(TestApp.Viewer));
    }

    [Fact]
    public async Task 無法更新最近存取時間時仍可使用待辦()
    {
        using var app = new TestApp();
        app.Execute("CREATE TRIGGER fail BEFORE UPDATE ON Clients BEGIN SELECT RAISE(ABORT, 'full'); END");
        await Expect(HttpStatusCode.OK, app.Http);
        Assert.Contains("無法更新最近存取時間", app.Logs.Text);
        Assert.Null((await app.Client("chatgpt")).LastAccessAtUtc);

        // 排除後，同一秒的下一個請求就會補記
        app.Execute("DROP TRIGGER fail");
        await Expect(HttpStatusCode.OK, app.Http);
        Assert.Equal(new DateTime(2026, 12, 22, 1, 0, 0, DateTimeKind.Utc), (await app.Client("chatgpt")).LastAccessAtUtc);
    }

    [Fact]
    public async Task 記錄途中請求取消_同一秒的下一個請求會補記()
    {
        using var app = new TestApp();
        var id = (await app.Client("chatgpt")).Id;
        await using var db = Database.Context(app.DatabasePath);
        var store = new SqliteClientStore(db, new(() => throw new InvalidOperationException()));
        var middleware = new LastAccess(_ => Task.CompletedTask, NullLogger<LastAccess>.Instance);

        // 已通過授權的請求，canceled 為 true 時代表對方已中斷連線
        Task Request(bool canceled)
        {
            var context = new DefaultHttpContext { RequestAborted = new(canceled), User = new(new ClaimsIdentity([new(ClaimTypes.NameIdentifier, $"{id}")])) };
            context.SetEndpoint(new(null, new(new AuthorizeAttribute()), null));
            return middleware.InvokeAsync(context, store, app.Clock);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Request(canceled: true));
        Assert.Null((await app.Client("chatgpt")).LastAccessAtUtc);
        await Request(canceled: false);
        Assert.Equal(new DateTime(2026, 12, 22, 1, 0, 0, DateTimeKind.Utc), (await app.Client("chatgpt")).LastAccessAtUtc);
    }
}
