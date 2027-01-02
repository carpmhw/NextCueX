using System.Net;
using System.Text.Json.Nodes;

namespace NextCueX.Tests;

/// <summary>管理 API 的異動結果，並核對資料庫實際儲存的內容。</summary>
public class AdminApiTests
{
    /// <summary>附上識別碼與版本送出異動。</summary>
    static Task<JsonNode> Change(AdminSession session, HttpMethod method, string path, int version, object? fields = null, HttpStatusCode expect = HttpStatusCode.OK)
    {
        var body = (JsonObject)(System.Text.Json.JsonSerializer.SerializeToNode(fields ?? new { })!);
        (body["requestId"], body["expectedVersion"]) = (TestApp.NewId(), version);
        return session.Send(method, path, body, expect);
    }

    [Fact]
    public async Task 系統總覽只含維運資訊_不含待辦內容_路徑_目的地_信箱與憑證()
    {
        using var app = TestApp.ForAdmin();
        app.Settings = [.. app.Settings, ("NextCueX:CloudflareTeam", FakeCloudflare.Team)];
        await app.Configure(true, "https://ntfy.example.com", "private-topic", FakeNtfy.Token, true, "abc.access", "secret-1");
        app.Restart();
        await app.BackedUp();
        await app.Manage(c => c.CreateAsync(new(TestApp.NewId(), "遠端", NextCueX.Core.ClientAuth.Cloudflare, null, FakeCloudflare.Audience, FakeCloudflare.Email), default));
        await app.Create("機密標題", new { notes = "機密備註" });
        var overview = (await (await AdminSession.SignedIn(app)).Get("/overview")).AsObject();

        static string Fields(JsonNode node) => string.Join(',', node.AsObject().Select(field => field.Key));
        Assert.Equal("asOfUtc,version,startedAtUtc,certificateExpiresAtUtc,warnings,database,backup,notifications", Fields(overview));
        Assert.Equal("sizeBytes,tasks,events,deliveries", Fields(overview["database"]!));
        Assert.Equal("count,lastBackupAtUtc", Fields(overview["backup"]!));
        Assert.Equal("enabled,isolated,pendingReminders,failing,summaries", Fields(overview["notifications"]!));
        var text = overview.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        foreach (var secret in new[] { "機密", app.DatabasePath, app.Paths.Backups, app.KeyPath, ".db", "ntfy", "private-topic", FakeNtfy.Token, "secret-1", "access",
            FakeCloudflare.Email, FakeCloudflare.Audience, "BEGIN", "PRIVATE" })
            Assert.DoesNotContain(secret, text);
    }

    [Fact]
    public async Task 新增_首次存取_停用_重設到刪除_統計與紀錄一致()
    {
        using var app = TestApp.ForAdmin();
        var session = await AdminSession.SignedIn(app);
        var created = await session.Send(HttpMethod.Post, "/clients", new { requestId = "r1", name = "每日摘要", auth = "Bearer" }, HttpStatusCode.Created);
        var (token, id) = ((string)created["token"]!, (int)created["client"]!["id"]!);
        Assert.Equal("ReadOnly", (string?)created["client"]!["access"]);
        Assert.Null((await session.Send(HttpMethod.Post, "/clients", new { requestId = "r1", name = "每日摘要", auth = "Bearer" }, HttpStatusCode.Created))["token"]);
        Assert.Equal(HttpStatusCode.OK, (await app.WithToken(token).GetAsync("/api/tasks")).StatusCode);

        await Change(session, HttpMethod.Post, $"/clients/{id}/enabled", 1, new { enabled = false });
        app.Clock.Now = app.Clock.Now.AddMinutes(3);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.WithToken(token).GetAsync("/api/tasks")).StatusCode);
        var list = await session.Get("/clients");
        Assert.Equal("5 4 1 3", $"{list["total"]} {list["enabled"]} {list["disabled"]} {list["writable"]}");
        var item = list["items"]!.AsArray().Single(c => (int)c!["id"]! == id)!;
        Assert.Equal("2026-12-22T01:00:00Z", (string?)item["lastAccessAtUtc"]);
        Assert.False((bool)item["enabled"]!);
        Assert.DoesNotContain("oken", list.ToJsonString());

        var reset = await Change(session, HttpMethod.Post, $"/clients/{id}/token", 2);
        Assert.NotEqual(token, (string?)reset["token"]);
        await Change(session, HttpMethod.Patch, $"/clients/{id}", 3, new { name = "摘要", access = "ReadWrite" });
        await Change(session, HttpMethod.Delete, $"/clients/{id}", 4);
        Assert.Equal(0, app.Sql<int>($"SELECT COUNT(*) FROM Clients WHERE Id={id}"));

        var audit = (await session.Get("/audit?limit=6"))["items"]!.AsArray();
        Assert.Equal(["DeleteClient 摘要", "UpdateClient 摘要", "ResetToken 每日摘要", "DisableClient 每日摘要", "CreateClient 每日摘要", "Login admin"],
            audit.Select(e => $"{e!["action"]} {e["target"]}"));
        Assert.Equal("ImportClients", (string?)(await session.Get($"/audit?before={(int)audit[^1]!["id"]! - 1}"))["items"]![0]!["action"]);
        foreach (var secret in new[] { token, (string)reset["token"]!, TestApp.AdminPassword })
        {
            Assert.DoesNotContain(secret, audit.ToJsonString());
            Assert.DoesNotContain(secret, app.Logs.Text);
        }
    }

    [Fact]
    public async Task 登入_Client_由後台建立後即可使用()
    {
        using var app = TestApp.ForAdmin();
        app.Settings = [.. app.Settings, ("NextCueX:CloudflareTeam", FakeCloudflare.Team)];
        app.Restart();
        var session = await AdminSession.SignedIn(app);
        Assert.True((bool)(await session.Get("/session"))["loginAvailable"]!);
        var created = await session.Send(HttpMethod.Post, "/clients",
            new { requestId = "r1", name = "ChatGPT 遠端", auth = "Cloudflare", access = "ReadWrite", audience = FakeCloudflare.Audience, email = FakeCloudflare.Email }, HttpStatusCode.Created);
        Assert.Null(created["token"]);
        Assert.Equal(HttpStatusCode.OK, (await app.ViaCloudflare(app.Cloudflare.Sign()).GetAsync("/api/tasks")).StatusCode);
        await Change(session, HttpMethod.Patch, $"/clients/{created["client"]!["id"]}", 1, new { email = "other@example.com" });
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.ViaCloudflare(app.Cloudflare.Sign()).GetAsync("/api/tasks")).StatusCode);
    }

    [Fact]
    public async Task 不合規則的異動回報欄位代碼且資料不變()
    {
        using var app = TestApp.ForAdmin();
        var session = await AdminSession.SignedIn(app);
        const string All = "SELECT group_concat(Id || Name || Access || Enabled || TokenHash || Version) FROM Clients";
        var before = app.Sql<string>(All);
        async Task Rejects(string code, object fields, HttpStatusCode status = HttpStatusCode.BadRequest)
        {
            var body = (JsonObject)System.Text.Json.JsonSerializer.SerializeToNode(fields)!;
            body["requestId"] = TestApp.NewId();
            Assert.Equal(code, (string?)(await session.Send(HttpMethod.Post, "/clients", body, status))["code"]);
        }
        await Rejects("CLIENT_NAME_INVALID", new { name = " ", auth = "Bearer" });
        await Rejects("CLIENT_NAME_TAKEN", new { name = "CLAUDE", auth = "Bearer" }, HttpStatusCode.Conflict);
        await Rejects("CLIENT_AUTH_INVALID", new { name = "a" });
        await Rejects("VALIDATION_FAILED", new { name = "a", auth = "Password" });
        await Rejects("VALIDATION_FAILED", new { name = "a", auth = "Bearer", token = "自訂" });
        await Rejects("CLOUDFLARE_TEAM_MISSING", new { name = "a", auth = "Cloudflare", audience = "aud", email = "me@example.com" });
        Assert.Equal("CLIENT_NOT_FOUND", (string?)(await Change(session, HttpMethod.Delete, "/clients/99", 1, expect: HttpStatusCode.NotFound))["code"]);
        Assert.Equal("VERSION_CONFLICT", (string?)(await Change(session, HttpMethod.Patch, "/clients/1", 9, new { name = "x" }, HttpStatusCode.Conflict))["code"]);
        await session.Get("/audit?limit=101", HttpStatusCode.BadRequest);
        await session.Get("/不存在", HttpStatusCode.NotFound);
        Assert.Equal(before, app.Sql<string>(All));
    }

    [Fact]
    public async Task 名單為空仍可建立第一個_Client()
    {
        using var app = TestApp.ForAdmin();
        var session = await AdminSession.SignedIn(app);
        foreach (var client in (await session.Get("/clients"))["items"]!.AsArray())
            await Change(session, HttpMethod.Delete, $"/clients/{client!["id"]}", (int)client["version"]!);
        app.Restart(); // 部署設定仍有舊名單
        await session.Login();
        Assert.Empty((await session.Get("/clients"))["items"]!.AsArray());
        var created = await session.Send(HttpMethod.Post, "/clients", new { requestId = "r1", name = "第一個", auth = "Bearer" }, HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.OK, (await app.WithToken((string?)created["token"]).GetAsync("/api/tasks")).StatusCode);
    }
}
