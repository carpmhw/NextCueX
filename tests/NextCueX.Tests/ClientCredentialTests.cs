using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NextCueX.Core;
using NextCueX.Infrastructure;

namespace NextCueX.Tests;

/// <summary>Bearer 的效期與輪替、Client 備註，以及重送時的隱私。時鐘起點為台北 2026-12-22 09:00。</summary>
public class ClientCredentialTests
{
    const string Dates = "ifnull(BearerCreatedAtUtc,'-') || ' ' || ifnull(RotatedAtUtc,'-') || ' ' || ifnull(ExpiresAtUtc,'-')";

    /// <summary>資料庫儲存的首次建立、最近輪替與到期時間。</summary>
    static string Stored(TestApp app, string name) => app.Sql<string>($"SELECT {Dates} FROM Clients WHERE Name='{name}'");

    /// <summary>以最新版本重設 token。</summary>
    static async Task<ClientResult> Reset(TestApp app, string name, string? expiresAt = null)
    {
        var client = await app.Client(name);
        return await app.Manage(c => c.ResetTokenAsync(client.Id, new(TestApp.NewId(), client.Version, expiresAt), default));
    }

    /// <summary>以 token 讀取待辦的狀態碼。</summary>
    static async Task<HttpStatusCode> Read(TestApp app, string? token) => (await app.WithToken(token).GetAsync("/api/tasks")).StatusCode;

    /// <summary>核對異動遭拒的代碼。</summary>
    static async Task Rejects(string code, TestApp app, Func<ClientService, Task<ClientResult>> action) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<TodoException>(() => app.Manage(action))).Code);

    [Fact]
    public async Task 建立時記錄首次建立_重設保留它並更新輪替與新期限_權限與啟停不變()
    {
        using var app = new TestApp();
        var created = await app.Manage(c => c.CreateAsync(new("r1", "平板", ClientAuth.Bearer, ExpiresAt: "2026-12-29T18:00+08:00"), default));
        Assert.Equal("2026-12-22T01:00:00Z - 2026-12-29T10:00:00Z", Stored(app, "平板"));
        await app.Manage(c => c.SetEnabledAsync(created.Client.Id, new("r2", 1, false), default));

        app.Clock.Now = app.Clock.Now.AddDays(1);
        var reset = await Reset(app, "平板", "2027-01-31T00:00:00+08:00");
        Assert.Equal("2026-12-22T01:00:00Z 2026-12-23T01:00:00Z 2027-01-30T16:00:00Z", Stored(app, "平板"));
        Assert.Equal((false, ClientAccess.ReadOnly), (reset.Client.Enabled, reset.Client.Access));

        await Reset(app, "平板");
        Assert.Equal("2026-12-22T01:00:00Z 2026-12-23T01:00:00Z -", Stored(app, "平板"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Read(app, created.Token));
    }

    [Theory]
    [InlineData("2026-12-22T09:00:00+08:00", "CLIENT_EXPIRY_INVALID")] // 等於現在
    [InlineData("2026-12-22T00:59:59Z", "CLIENT_EXPIRY_INVALID")]
    [InlineData("2026-12-29T18:00", "VALIDATION_FAILED")] // 缺少時差
    [InlineData("2026-12-29", "VALIDATION_FAILED")]
    [InlineData("", "VALIDATION_FAILED")]
    public async Task 無效的期限遭拒_既有_Token_與日期不變(string expiresAt, string code)
    {
        using var app = new TestApp();
        var created = await app.Manage(c => c.CreateAsync(new("r1", "平板", ClientAuth.Bearer, ExpiresAt: "2026-12-29T18:00+08:00"), default));
        const string All = $"SELECT group_concat(Name || ifnull(TokenHash,'') || Version || {Dates}) FROM Clients";
        var before = app.Sql<string>(All);
        await Rejects(code, app, c => c.CreateAsync(new("r2", "手錶", ClientAuth.Bearer, ExpiresAt: expiresAt), default));
        await Rejects(code, app, c => c.ResetTokenAsync(created.Client.Id, new("r3", 1, expiresAt), default));
        Assert.Equal(before, app.Sql<string>(All));
        Assert.Equal(HttpStatusCode.OK, await Read(app, created.Token));
        await Rejects("VERSION_CONFLICT", app, c => c.ResetTokenAsync(created.Client.Id, new("r4", 9, expiresAt), default)); // 先比對版本
    }

    [Fact]
    public async Task 登入_Client_不可指定期限或重設_日期留空且驗證不受時間影響()
    {
        using var app = new TestApp { Settings = [("NextCueX:CloudflareTeam", FakeCloudflare.Team)] };
        app.Restart();
        CreateClient Command(string id, string? expiresAt) => new(id, "遠端", ClientAuth.Cloudflare, null, FakeCloudflare.Audience, FakeCloudflare.Email, expiresAt);
        await Rejects("CLIENT_AUTH_INVALID", app, c => c.CreateAsync(Command("r1", "2026-12-29T18:00+08:00"), default));
        var created = await app.Manage(c => c.CreateAsync(Command("r2", null), default));
        await Rejects("CLIENT_AUTH_INVALID", app, c => c.ResetTokenAsync(created.Client.Id, new("r3", 1, "2026-12-29T18:00+08:00"), default));
        Assert.Equal("- - -", Stored(app, "遠端"));

        Assert.Equal(HttpStatusCode.OK, (await app.ViaCloudflare(app.Cloudflare.Sign()).GetAsync("/api/tasks")).StatusCode);
        app.Clock.Now = app.Clock.Now.AddDays(40);
        var client = await app.Client("遠端");
        Assert.Equal((false, false, false), (client.Expired, client.ExpiringSoon, client.Idle));
        Assert.Equal(HttpStatusCode.OK, (await app.ViaCloudflare(app.Cloudflare.Sign()).GetAsync("/api/tasks")).StatusCode);
    }

    [Fact]
    public async Task 到期當下起_REST_與_MCP_都回_401_不更新最近存取_統計不變_重設後恢復()
    {
        using var app = new TestApp();
        var token = (await app.Manage(c => c.CreateAsync(new("r1", "平板", ClientAuth.Bearer, ExpiresAt: "2026-12-22T10:00:00+08:00"), default))).Token;
        app.Clock.Now = DateTimeOffset.Parse("2026-12-22T09:59:59.9+08:00");
        Assert.Equal(HttpStatusCode.OK, await Read(app, token));
        await app.Create("唯讀不可寫", expect: HttpStatusCode.Forbidden, http: app.WithToken(token));
        await using (await TestApp.Mcp(app.WithToken(token))) { }
        var before = await app.Manage(c => c.ListAsync(default));

        var invalid = await (await app.WithToken("unknown").GetAsync("/api/tasks")).Content.ReadAsStringAsync();
        foreach (var moment in new[] { "2026-12-22T10:00:00+08:00", "2026-12-22T10:00:01+08:00", "2026-12-23T10:00:00+08:00" })
        {
            app.Clock.Now = DateTimeOffset.Parse(moment);
            var refused = await app.WithToken(token).GetAsync("/api/tasks");
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            Assert.Equal(invalid, await refused.Content.ReadAsStringAsync()); // 不揭露是因為過期
            await app.Create("過期不可寫", expect: HttpStatusCode.Unauthorized, http: app.WithToken(token));
            Assert.Equal(HttpStatusCode.Unauthorized, (await app.WithToken(token).PostAsync("/mcp", null)).StatusCode);
        }
        var after = await app.Manage(c => c.ListAsync(default));
        Assert.Equal((before.Total, before.Enabled, before.Disabled, before.Writable), (after.Total, after.Enabled, after.Disabled, after.Writable));
        var client = await app.Client("平板");
        Assert.Equal((true, true, new DateTime(2026, 12, 22, 1, 59, 59, DateTimeKind.Utc)), (client.Enabled, client.Expired, client.LastAccessAtUtc!.Value));

        foreach (var enabled in new[] { false, true })
            client = await Enable(app, enabled);
        Assert.Equal(HttpStatusCode.Unauthorized, await Read(app, token));
        var renewed = await Reset(app, "平板");
        Assert.Equal(HttpStatusCode.OK, await Read(app, renewed.Token));
        Assert.Equal(HttpStatusCode.Unauthorized, await Read(app, token));
        app.Clock.Now = app.Clock.Now.AddYears(5);
        Assert.Equal(HttpStatusCode.OK, await Read(app, renewed.Token)); // 無期限

        static async Task<ClientDetail> Enable(TestApp app, bool enabled)
        {
            var client = await app.Client("平板");
            await app.Manage(c => c.SetEnabledAsync(client.Id, new(TestApp.NewId(), client.Version, enabled), default));
            return await app.Client("平板");
        }
    }

    [Fact]
    public async Task 提示依七天與三十天邊界計算_停用或過期時不催促()
    {
        using var app = new TestApp();
        var start = app.Clock.Now;
        await app.Manage(c => c.CreateAsync(new("r1", "平板", ClientAuth.Bearer, ExpiresAt: start.AddDays(40).ToString("yyyy-MM-ddTHH:mm:sszzz")), default));
        async Task<string> Hints(TimeSpan elapsed, string name = "平板")
        {
            app.Clock.Now = start + elapsed;
            var client = await app.Client(name);
            return $"{client.Expired} {client.ExpiringSoon} {client.Idle}";
        }
        var second = TimeSpan.FromSeconds(1);
        app.Execute("UPDATE Clients SET LastAccessAtUtc='2026-12-22T01:00:00Z' WHERE Name='平板'");
        Assert.Equal("False False False", await Hints(TimeSpan.FromDays(30) - second));
        Assert.Equal("False False True", await Hints(TimeSpan.FromDays(30)));
        Assert.Equal("False False True", await Hints(TimeSpan.FromDays(33) - second));
        Assert.Equal("False True True", await Hints(TimeSpan.FromDays(33)));
        Assert.Equal("False True True", await Hints(TimeSpan.FromDays(40) - second));
        Assert.Equal("True False False", await Hints(TimeSpan.FromDays(40)));
        Assert.Equal("False False False", await Hints(TimeSpan.FromDays(40), "claude")); // 從未存取不算閒置

        app.Execute("UPDATE Clients SET Enabled=0 WHERE Name='平板'");
        Assert.Equal("False False False", await Hints(TimeSpan.FromDays(39)));
        Assert.Equal("True False False", await Hints(TimeSpan.FromDays(40)));
    }

    [Fact]
    public async Task 兩種_Client_都可編輯與清空備註_省略時保留_憑證與效期不變()
    {
        using var app = new TestApp(TestApp.ChatGpt, new TestClient("遠端", "", Audience: FakeCloudflare.Audience));
        const string Notes = "SELECT group_concat(Name || ':' || ifnull(Purpose,'-') || ':' || ifnull(Device,'-')) FROM Clients";
        var hash = app.Sql<string>("SELECT TokenHash FROM Clients WHERE Id=1");
        foreach (var id in new[] { 1, 2 })
            await app.Manage(c => c.UpdateAsync(id, new($"a{id}", 1, Purpose: " <b>摘要</b> ", Device: "平板"), default));
        Assert.Equal("chatgpt:<b>摘要</b>:平板,遠端:<b>摘要</b>:平板", app.Sql<string>(Notes));
        await app.Manage(c => c.UpdateAsync(1, new("b1", 2, Device: ""), default));
        await app.Manage(c => c.UpdateAsync(2, new("b2", 2, Name: "遠端手機"), default));
        Assert.Equal("chatgpt:<b>摘要</b>:-,遠端手機:<b>摘要</b>:平板", app.Sql<string>(Notes));
        Assert.Equal(hash, app.Sql<string>("SELECT TokenHash FROM Clients WHERE Id=1"));
        Assert.Equal("- - -", Stored(app, "chatgpt"));
        Assert.Equal(("<b>摘要</b>", null), ((await app.Client("chatgpt")).Purpose, (await app.Client("chatgpt")).Device));

        var details = (await app.Manage(c => c.ListAuditAsync(null, 4, default))).Select(e => e.Detail);
        Assert.Equal(["名稱 遠端 → 遠端手機", "裝置備註已更新", "用途已更新；裝置備註已更新", "用途已更新；裝置備註已更新"], details);

        await app.Manage(c => c.UpdateAsync(1, new("c1", 3, Purpose: new string('字', 100)), default));
        await Rejects("CLIENT_PURPOSE_INVALID", app, c => c.UpdateAsync(1, new("c2", 4, Purpose: new string('字', 101)), default));
        await Rejects("CLIENT_DEVICE_INVALID", app, c => c.CreateAsync(new("c3", "手錶", ClientAuth.Bearer, Device: new string('字', 101)), default));
        await Rejects("VALIDATION_FAILED", app, c => c.UpdateAsync(1, new("c4", 4, Device: " "), default)); // 原本就是空的，沒有變更
    }

    [Fact]
    public async Task 重送不重複異動_到期後仍回原結果_內容不同則衝突_紀錄與日誌沒有憑證或備註()
    {
        using var app = TestApp.ForAdmin();
        var session = await AdminSession.SignedIn(app);
        object Create(string expiresAt = "2026-12-22T09:10:00+08:00", string purpose = "機密用途") =>
            new { requestId = "r1", name = "平板", auth = "Bearer", expiresAt, purpose, device = "機密裝置" };
        var created = await session.Send(HttpMethod.Post, "/clients", Create(), HttpStatusCode.Created);
        var path = $"/clients/{created["client"]!["id"]}";
        object Reset(string? expiresAt) => new { requestId = "r2", expectedVersion = 1, expiresAt };
        var reset = await session.Send(HttpMethod.Post, $"{path}/token", Reset("2026-12-22T09:20:00+08:00"));
        object edit = new { requestId = "r3", expectedVersion = 2, device = "機密新裝置" };
        var edited = await session.Send(HttpMethod.Patch, path, edit);

        app.Clock.Now = app.Clock.Now.AddMinutes(25); // 兩個期限都已過
        const string All = $"SELECT group_concat(Name || ifnull(TokenHash,'') || Version || ifnull(Purpose,'') || ifnull(Device,'') || {Dates}) || (SELECT COUNT(*) FROM AuditEntries WHERE Result='OK') FROM Clients";
        var before = app.Sql<string>(All);
        var again = new[]
        {
            await session.Send(HttpMethod.Post, "/clients", Create(), HttpStatusCode.Created),
            await session.Send(HttpMethod.Post, $"{path}/token", Reset("2026-12-22T09:20:00+08:00")),
            await session.Send(HttpMethod.Patch, path, edit),
        };
        foreach (var (first, replay) in new[] { created, reset, edited }.Zip(again))
        {
            Assert.Null(replay["token"]);
            Assert.Equal(first["client"]!.ToJsonString(), replay["client"]!.ToJsonString());
        }
        foreach (var changed in new[] { Create(expiresAt: "2027-12-22T09:10:00+08:00"), Create(purpose: "其他用途") })
            Assert.Equal("REQUEST_ID_REUSED", (string?)(await session.Send(HttpMethod.Post, "/clients", changed, HttpStatusCode.Conflict))["code"]);
        foreach (var changed in new[] { Reset("2027-12-22T09:20:00+08:00"), Reset(null) })
            Assert.Equal("REQUEST_ID_REUSED", (string?)(await session.Send(HttpMethod.Post, $"{path}/token", changed, HttpStatusCode.Conflict))["code"]);
        Assert.Equal(before, app.Sql<string>(All));
        await session.Send(HttpMethod.Patch, path, new { requestId = "r4", expectedVersion = 3, expiresAt = "2027-12-22T09:10:00+08:00" }, HttpStatusCode.BadRequest); // 不可直接延長

        var item = (await session.Get("/clients"))["items"]!.AsArray().Single(c => (string?)c!["name"] == "平板")!;
        Assert.Equal("機密用途 機密新裝置", $"{item["purpose"]} {item["device"]}");
        await app.Get("/api/tasks");
        await using (var mcp = await app.Mcp())
            await mcp.ListToolsAsync();
        var kept = string.Concat(again.Select(r => r.ToString())) + app.Logs.Text
            + app.Sql<string>("SELECT group_concat(ResponseJson) FROM AdminRequests") + app.Sql<string>("SELECT group_concat(ifnull(Target,'') || ifnull(Detail,'')) FROM AuditEntries");
        foreach (var secret in new[] { "機密", (string)created["token"]!, (string)reset["token"]!, app.Sql<string>("SELECT TokenHash FROM Clients WHERE Name='平板'") })
            Assert.DoesNotContain(secret, kept);
        Assert.DoesNotContain("機密", again[0].ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    [Fact]
    public async Task 異動紀錄無法寫入時_重設與日期一起回復()
    {
        using var app = new TestApp();
        app.Execute("CREATE TRIGGER fail BEFORE INSERT ON AuditEntries BEGIN SELECT RAISE(ABORT, 'full'); END");
        await Assert.ThrowsAsync<DbUpdateException>(() => Reset(app, "chatgpt", "2026-12-29T18:00+08:00"));
        Assert.Equal("- - -", Stored(app, "chatgpt"));
        Assert.Equal(HttpStatusCode.OK, await Read(app, TestApp.ChatGpt.Token));
    }

    [Fact]
    public async Task 由上一版升級後_沿用憑證與權限_日期未知_舊請求仍可重送_日後可記錄輪替()
    {
        using var app = new TestApp();
        await app.Manage(c => c.SetEnabledAsync(2, new("off", 1, false), default));
        app.Release();
        using (var db = Database.Context(app.DatabasePath))
            db.GetService<IMigrator>().Migrate("20270101145544_SummarySettings");
        // 上一版實際寫入的內容格式。雜湊與回應任一項不相容，升級後的重送都會失敗。
        var requests = new[]
        {
            ("old-create", """{"operation":"CreateClient","content":{"name":"chatgpt","auth":"Bearer","access":"ReadWrite","audience":"a","email":"b"}}"""),
            ("old-update", """{"operation":"UpdateClient","targetId":1,"content":{"expectedVersion":1,"name":"chatgpt","access":"ReadWrite","audience":"a","email":"b"}}"""),
            ("old-reset", """{"operation":"ResetToken","targetId":1,"content":{"expectedVersion":1}}"""),
        };
        const string Response = """{"client":{"id":1,"name":"chatgpt","auth":"Bearer","access":"ReadWrite","enabled":true,"version":2,"createdAtUtc":"2026-12-22T01:00:00Z"}}""";
        foreach (var (id, content) in requests)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
            app.Execute($"INSERT INTO AdminRequests (RequestId, ContentHash, ResponseJson, CreatedAtUtc) VALUES ('{id}', '{hash}', '{Response}', '2026-12-22T01:00:00Z')");
        }
        const string All = "SELECT group_concat(Name || Access || Enabled || TokenHash || Version) FROM Clients";
        var before = app.Sql<string>(All);

        app.RestartWithoutClients();
        Assert.Equal(before, app.Sql<string>(All));
        foreach (var client in (await app.Manage(c => c.ListAsync(default))).Items)
            Assert.Equal("- - -", Stored(app, client.Name));
        app.Clock.Now = app.Clock.Now.AddYears(5);
        Assert.Equal(HttpStatusCode.OK, await Read(app, TestApp.ChatGpt.Token));
        Assert.Equal(HttpStatusCode.Unauthorized, await Read(app, TestApp.Claude.Token));
        foreach (var replay in new[]
        {
            await app.Manage(c => c.CreateAsync(new("old-create", "chatgpt", ClientAuth.Bearer, ClientAccess.ReadWrite, "a", "b"), default)),
            await app.Manage(c => c.UpdateAsync(1, new("old-update", 1, "chatgpt", ClientAccess.ReadWrite, "a", "b"), default)),
            await app.Manage(c => c.ResetTokenAsync(1, new("old-reset", 1), default)),
        })
            Assert.Equal((null, 2), (replay.Token, replay.Client.Version));
        Assert.Equal(before, app.Sql<string>(All));

        await Reset(app, "chatgpt");
        Assert.Equal("- 2031-12-22T01:00:00Z -", Stored(app, "chatgpt"));
    }
}
