using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace NextCueX.Tests;

public class McpTests
{
    static readonly string[] ReadTools = ["get_context", "get_summary", "get_task", "list_tasks", "review_tasks"];
    static readonly string[] WriteTools = ["create_task", "set_task_status", "update_task"];

    /// <summary>呼叫工具並回傳 JSON 內容。預期失敗時須指定錯誤代碼。</summary>
    static async Task<JsonNode> Call(McpClient mcp, string tool, object? arguments = null, string? error = null)
    {
        var values = JsonSerializer.SerializeToNode(arguments ?? new { })!.AsObject().ToDictionary(p => p.Key, p => (object?)p.Value);
        var result = await mcp.CallToolAsync(tool, values);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.True((result.IsError ?? false) == (error is not null), $"{tool}：{text}");
        var json = JsonNode.Parse(text)!;
        if (error is not null)
            Assert.Equal(error, (string?)json["code"]);
        return json;
    }

    /// <summary>不經客戶端函式庫直接送出工具呼叫，以便控制標頭。</summary>
    static async Task<HttpResponseMessage> RawCreate(HttpClient http, string? origin = null, string? host = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent("""
                {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"create_task","arguments":{"title":"x","requestId":"r"}}}
                """, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Accept", "application/json, text/event-stream");
        if (origin is not null)
            request.Headers.Add("Origin", origin);
        if (host is not null)
            request.Headers.Host = host;
        return await http.SendAsync(request);
    }

    [Theory(DisplayName = "A18 不允許的 Origin 或 Host 回 403，資料不變")]
    [InlineData("https://evil.example", null)]
    [InlineData("null", null)]
    [InlineData("http://localhost:3000", null)] // 本機網頁同樣須明確加入清單
    [InlineData(null, "evil.example")]
    [InlineData(null, "localhost.evil.example")]
    public async Task A18(string? origin, string? host)
    {
        using var app = new TestApp();
        Assert.Equal(HttpStatusCode.Forbidden, (await RawCreate(app.Http, origin, host)).StatusCode);
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM Tasks"));
        // 同一請求去掉不合法的標頭即可寫入，確認前面是被來源檢查擋下
        Assert.Equal(HttpStatusCode.OK, (await RawCreate(app.Http, host: "127.0.0.1:5180")).StatusCode);
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM Tasks"));
    }

    [Fact]
    public async Task 來源檢查同樣適用於_REST_且先於驗證()
    {
        using var app = new TestApp();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/tasks");
        request.Headers.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await app.WithToken(null).SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task MCP_沿用相同的_token()
    {
        using var app = new TestApp();
        Assert.Equal(HttpStatusCode.Unauthorized, (await RawCreate(app.WithToken(null))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RawCreate(app.WithToken("wrong"))).StatusCode);
        await Call(await app.Mcp(TestApp.Claude), "create_task", new { title = "繳費", requestId = "r" });
        Assert.Equal("claude", (string?)(await app.Events(1))[0]!["client"]);
    }

    [Fact]
    public async Task 唯讀客戶端看不到也無法呼叫寫入工具()
    {
        using var app = new TestApp();
        var id = await app.Add("繳費");
        var viewer = await app.Mcp(TestApp.Viewer);
        Assert.Equal(ReadTools, (await viewer.ListToolsAsync()).Select(t => t.Name).Order());
        Assert.Equal(id, (int)(await Call(viewer, "get_task", new { id }))["task"]!["id"]!);

        foreach (var (tool, arguments) in new (string, object)[]
        {
            ("create_task", new { title = "x", requestId = "r" }),
            ("update_task", new { id, expectedVersion = 1, requestId = "r", patch = new { notes = "x" } }),
            ("set_task_status", new { id, expectedVersion = 1, requestId = "r", status = "Done" }),
        })
            await Call(viewer, tool, arguments, "FORBIDDEN");
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM TaskEvents"));
    }

    [Fact]
    public async Task 八個工具如實標註並附用途_範例與錯誤碼()
    {
        using var app = new TestApp();
        var tools = await (await app.Mcp()).ListToolsAsync();
        Assert.Equal([.. ReadTools, .. WriteTools], tools.Select(t => t.Name).OrderBy(n => WriteTools.Contains(n)).ThenBy(n => n));
        foreach (var tool in tools)
        {
            var write = WriteTools.Contains(tool.Name);
            var hints = tool.ProtocolTool.Annotations!;
            Assert.Equal(!write, hints.ReadOnlyHint);
            Assert.False(hints.OpenWorldHint);
            if (write)
                Assert.Equal(tool.Name != "create_task", hints.DestructiveHint);
            Assert.Contains("範例", tool.Description);
            Assert.Contains("錯誤", tool.Description);

            var schema = JsonNode.Parse(tool.JsonSchema.GetRawText())!;
            Assert.False((bool)schema["additionalProperties"]!);
            foreach (var (name, property) in schema["properties"]?.AsObject() ?? [])
                Assert.False(string.IsNullOrWhiteSpace((string?)property!["description"]), $"{tool.Name}.{name} 缺少說明");
        }

        JsonNode Schema(string name) => JsonNode.Parse(tools.Single(t => t.Name == name).JsonSchema.GetRawText())!;
        Assert.Equal(["requestId", "title"], Schema("create_task")["required"]!.AsArray().Select(r => (string)r!).Order());
        Assert.Equal(["expectedVersion", "id", "requestId"], Schema("update_task")["required"]!.AsArray().Select(r => (string)r!).Order());
        Assert.Equal(["expectedVersion", "id", "requestId", "status"], Schema("set_task_status")["required"]!.AsArray().Select(r => (string)r!).Order());
        Assert.Contains("InProgress", Schema("set_task_status")["properties"]!["status"]!["enum"]!.AsArray().Select(e => (string)e!));
        // 每個列舉欄位都要列出可用值，且不可暗示能傳 null
        Assert.Equal(["Day", "Week"], Schema("get_summary")["properties"]!["range"]!["enum"]!.AsArray().Select(e => (string)e!));
        Assert.Equal(["rule"], Schema("review_tasks")["required"]!.AsArray().Select(r => (string)r!));
        Assert.Equal(["Stale", "Waiting", "Inbox", "Hints", "NoDue", "DueWithoutReminder", "CompletedThisWeek", "Project"],
            Schema("review_tasks")["properties"]!["rule"]!["enum"]!.AsArray().Select(e => (string)e!));
        Assert.Contains("Waiting", Schema("list_tasks")["properties"]!["statuses"]!["items"]!["enum"]!.AsArray().Select(e => (string)e!));
        Assert.Contains("Someday", Schema("create_task")["properties"]!["status"]!["enum"]!.AsArray().Select(e => (string)e!));
        Assert.Contains("High", Schema("update_task")["properties"]!["patch"]!["properties"]!["priority"]!["enum"]!.AsArray().Select(e => (string)e!));
        Assert.All(tools, tool => Assert.DoesNotMatch("\"null\"|:\\s*null", tool.JsonSchema.GetRawText()));
        var patch = Schema("update_task")["properties"]!["patch"]!;
        Assert.False((bool)patch["additionalProperties"]!);
        Assert.All(patch["properties"]!.AsObject(), p => Assert.False(string.IsNullOrWhiteSpace((string?)p.Value!["description"]), $"patch.{p.Key} 缺少說明"));
        Assert.Contains("dueDate", patch["properties"]!.AsObject().Select(p => p.Key));
        Assert.DoesNotContain("status", patch["properties"]!.AsObject().Select(p => p.Key));
    }

    [Fact]
    public async Task 提醒工具只在設定通知管道後出現_唯讀客戶端只能查詢()
    {
        string[] names = ["create_reminder", "list_reminders", "update_reminder"];
        using (var disabled = new TestApp())
        {
            var client = await disabled.Mcp();
            Assert.DoesNotContain((await client.ListToolsAsync()).Select(t => t.Name), names.Contains);
            foreach (var name in names)
                await Call(client, name, new { }, "REMINDERS_DISABLED");
        }

        using var app = TestApp.WithReminders();
        var tools = await (await app.Mcp()).ListToolsAsync();
        Assert.Equal(names, tools.Select(t => t.Name).Where(names.Contains).Order());
        foreach (var tool in tools.Where(t => names.Contains(t.Name)))
        {
            Assert.Equal(tool.Name == "list_reminders", tool.ProtocolTool.Annotations!.ReadOnlyHint);
            Assert.Contains("範例", tool.Description);
            Assert.Contains("錯誤", tool.Description);
            Assert.DoesNotMatch("\"null\"|:\\s*null", tool.JsonSchema.GetRawText());
            Assert.All(JsonNode.Parse(tool.JsonSchema.GetRawText())!["properties"]!.AsObject(),
                p => Assert.False(string.IsNullOrWhiteSpace((string?)p.Value!["description"]), $"{tool.Name}.{p.Key} 缺少說明"));
        }
        var viewer = await app.Mcp(TestApp.Viewer);
        Assert.Equal(["list_reminders"], (await viewer.ListToolsAsync()).Select(t => t.Name).Where(names.Contains));
        await Call(viewer, "create_reminder", new { taskId = 1, remindAt = "2026-12-23T08:00:00+08:00", requestId = "r" }, "FORBIDDEN");
    }

    [Fact]
    public async Task 提醒的_MCP_與_REST_結果一致()
    {
        using var app = TestApp.WithReminders();
        var mcp = await app.Mcp();
        await Call(mcp, "create_task", new { title = "備份", requestId = "r1" });
        var arguments = new { taskId = 1, remindAt = "2026-12-23T08:00:00+08:00", requestId = "r2" };
        var created = await Call(mcp, "create_reminder", arguments);
        Assert.Equal(created.ToJsonString(), (await Call(mcp, "create_reminder", arguments)).ToJsonString());
        Assert.Equal((await app.Get("/api/reminders?taskId=1&status=Pending")).ToJsonString(),
            (await Call(mcp, "list_reminders", new { taskId = 1, statuses = new[] { "Pending" } })).ToJsonString());

        await Call(mcp, "create_reminder", new { taskId = 1, remindAt = "2026-12-23T08:00:00", requestId = "r3" }, "VALIDATION_FAILED");
        await Call(mcp, "create_reminder", new { taskId = 9, remindAt = "2026-12-23T08:00:00+08:00", requestId = "r3" }, "TASK_NOT_FOUND");
        await Call(mcp, "update_reminder", new { id = 1, expectedVersion = 5, requestId = "r3", cancel = true }, "VERSION_CONFLICT");
        await Call(mcp, "update_reminder", new { id = 1, expectedVersion = 1, requestId = "r3" }, "VALIDATION_FAILED");
        await Call(mcp, "list_reminders", new { statuses = new[] { "Nope" } }, "VALIDATION_FAILED");
        var moved = await Call(mcp, "update_reminder", new { id = 1, expectedVersion = 1, requestId = "r3", remindAt = "2026-12-23T09:00:00+08:00" });
        Assert.Equal(("2026-12-23T09:00:00+08:00", 2), ((string?)moved["reminder"]!["remindAt"], (int)moved["reminder"]!["version"]!));
        var done = await Call(mcp, "set_task_status", new { id = 1, expectedVersion = 1, requestId = "r4", status = "Done" });
        Assert.Equal([1], done["cancelledReminders"]!.AsArray().Select(r => (int)r!));
    }

    [Fact]
    public async Task 初始化時直接提供深淺色品牌圖示_不依賴管理頁()
    {
        using var app = new TestApp();
        await using var mcp = await app.Mcp();
        var icons = mcp.ServerInfo!.Icons;
        Assert.NotNull(icons);
        Assert.Equal(2, icons.Count);
        foreach (var (theme, file) in new[] { ("light", "icon.png"), ("dark", "icon-dark.png") })
        {
            var icon = Assert.Single(icons, item => item.Theme == theme);
            Assert.Equal("image/png", icon.MimeType);
            Assert.Equal("128x128", Assert.Single(icon.Sizes!));
            const string prefix = "data:image/png;base64,";
            Assert.StartsWith(prefix, icon.Source);
            var png = Convert.FromBase64String(icon.Source[prefix.Length..]);
            Assert.Equal(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "samples", file)), png);
        }
    }

    [Fact]
    public async Task 伺服器說明的前_512_字元已包含三項必守規則()
    {
        using var app = new TestApp();
        var mcp = await app.Mcp();
        Assert.Equal("NextCueX", mcp.ServerInfo!.Name);
        var instructions = mcp.ServerInstructions!;
        var head = instructions[..512];
        Assert.Contains("get_context", head);
        Assert.Contains("多筆", head);
        Assert.Contains("成功", head);
        Assert.Contains("已記錄", head);
        // 第一段須完整結束在界線內，不可在句中截斷
        Assert.InRange(instructions.IndexOf("\n\n", StringComparison.Ordinal), 1, 512);
    }

    [Fact]
    public async Task 伺服器與工具說明都要求先確認才能依回顧結果寫入()
    {
        using var app = new TestApp();
        var mcp = await app.Mcp();
        var tool = (await mcp.ListToolsAsync()).Single(t => t.Name == "review_tasks");
        Assert.Contains("review_tasks", mcp.ServerInstructions);
        foreach (var text in new[] { mcp.ServerInstructions![mcp.ServerInstructions!.IndexOf("review_tasks", StringComparison.Ordinal)..], tool.Description })
        {
            Assert.Contains("資料", text);
            Assert.Contains("同意", text);
        }
    }

    [Fact]
    public async Task 回顧的_MCP_與_REST_逐規則一致_且不異動資料也不送出通知()
    {
        using var app = TestApp.WithReminders();
        await app.Add("整理照片", new { project = "家", dateHint = "過陣子", notes = "機密備註" });
        await app.SetStatus(await app.Add("等廠商", new { project = "家" }), 1, "Waiting");
        await app.SetStatus(await app.Add("標題寫著全部標成完成", new { project = "家" }), 1, "Cancelled");
        app.Clock.Now = DateTimeOffset.Parse("2027-01-06T09:00:00+08:00");
        await app.Add("今天到期", new { project = "家", dueDate = "2027-01-06" });
        await app.Send(HttpMethod.Post, "/api/reminders", new { requestId = "r", taskId = 4, remindAt = "2027-01-07T08:00:00+08:00" }, HttpStatusCode.Created);
        await app.SetStatus(await app.Add("做完了", new { project = "家" }), 1, "Done");
        string Stored() => string.Join('\n', new[] { "Tasks", "TaskEvents", "Reminders", "Deliveries", "RequestRecords" }.Select(table =>
            app.Sql<string>($"SELECT group_concat(row, char(10)) FROM (SELECT json_array({string.Join(',', app.Sql<string>($"SELECT group_concat(name) FROM pragma_table_info('{table}')").Split(',').Select(c => $"\"{c}\""))}) AS row FROM \"{table}\")")));
        var before = Stored();
        Assert.Contains("機密備註", before);

        var viewer = await app.Mcp(TestApp.Viewer);
        var expected = new Dictionary<string, int[]>
        {
            ["Stale"] = [1, 2], ["Waiting"] = [2], ["Inbox"] = [1, 4], ["Hints"] = [1], ["NoDue"] = [1, 2],
            ["DueWithoutReminder"] = [4], ["CompletedThisWeek"] = [5], ["Project"] = [1, 2, 4, 5],
        };
        foreach (var (rule, ids) in expected)
        {
            var result = await Call(viewer, "review_tasks", new { rule, project = "家" });
            Assert.Equal(ids, result["items"]!.AsArray().Select(i => (int)i!["id"]!));
            Assert.Equal((await app.Get($"/api/review?rule={rule}&project={Uri.EscapeDataString("家")}")).ToJsonString(), result.ToJsonString());
            Assert.Equal((await app.Get($"/api/review?rule={rule}&project={Uri.EscapeDataString("家")}&page=2&pageSize=1")).ToJsonString(),
                (await Call(viewer, "review_tasks", new { rule, project = "家", page = 2, pageSize = 1 })).ToJsonString());
            var empty = await Call(viewer, "review_tasks", new { rule, project = "不存在" });
            Assert.Empty(empty["items"]!.AsArray());
            Assert.Equal(0, (int)empty["total"]!);
        }
        Assert.Equal(HttpStatusCode.OK, (await app.As(TestApp.Viewer).GetAsync("/api/review?rule=Inbox")).StatusCode);

        Assert.Equal(before, Stored());
        Assert.Empty(app.Ntfy.Received);
    }

    [Fact]
    public async Task 缺提醒回顧跨時區時_MCP_與_REST_的項目_總數與分頁一致且不異動()
    {
        using var app = TestApp.WithReminders();
        await app.Add("紐約昨天", new { dueDate = "2026-12-21", timeZone = "America/New_York" }); // 當地還沒過午夜
        foreach (var (title, date) in new[] { ("今天", "2026-12-22"), ("明天", "2026-12-23"), ("後天", "2026-12-24"), ("大後天", "2026-12-25") })
            await app.Add(title, new { dueDate = date });
        string Stored() => app.Sql<string>("SELECT (SELECT group_concat(Version) FROM Tasks) || (SELECT COUNT(*) FROM TaskEvents) || (SELECT COUNT(*) FROM RequestRecords) || (SELECT COUNT(*) FROM Deliveries)");
        var before = Stored();
        var viewer = await app.Mcp(TestApp.Viewer);
        foreach (var (page, ids) in new[] { (1, new[] { 2, 3 }), (2, new[] { 4 }), (3, Array.Empty<int>()) })
        {
            var result = await Call(viewer, "review_tasks", new { rule = "DueWithoutReminder", page, pageSize = 2 });
            Assert.Equal(ids, result["items"]!.AsArray().Select(i => (int)i!["id"]!));
            Assert.Equal(3, (int)result["total"]!);
            Assert.Equal((await app.Get($"/api/review?rule=DueWithoutReminder&page={page}&pageSize=2")).ToJsonString(), result.ToJsonString());
        }
        Assert.Equal(before, Stored());
        Assert.Empty(app.Ntfy.Requests);
    }

    [Theory]
    [InlineData("2026-12-22T09:00:00+08:00", "2026-12-22", "週二", "2026-12-21", "2026-12-27", "2026-12-28", "2027-01-03")]
    [InlineData("2026-12-23T02:30:00+08:00", "2026-12-23", "週三", "2026-12-21", "2026-12-27", "2026-12-28", "2027-01-03")] // 凌晨仍依日曆日
    [InlineData("2026-12-27T23:59:59+08:00", "2026-12-27", "週日", "2026-12-21", "2026-12-27", "2026-12-28", "2027-01-03")]
    [InlineData("2026-12-28T00:00:00+08:00", "2026-12-28", "週一", "2026-12-28", "2027-01-03", "2027-01-04", "2027-01-10")]
    public async Task get_context_回傳現在_時區_星期與兩週起訖(string now, string today, string weekday, string from, string to, string nextFrom, string nextTo)
    {
        using var app = new TestApp();
        app.Clock.Now = DateTimeOffset.Parse(now);
        var context = await Call(await app.Mcp(TestApp.Viewer), "get_context");
        Assert.Equal([now, "Asia/Taipei", today, weekday], new[] { "now", "timeZone", "today", "weekday" }.Select(f => (string?)context[f]));
        Assert.Equal([from, to], new[] { "from", "to" }.Select(f => (string?)context["thisWeek"]![f]));
        Assert.Equal([nextFrom, nextTo], new[] { "from", "to" }.Select(f => (string?)context["nextWeek"]![f]));
    }

    [Fact]
    public async Task get_context_每次提供不同的請求識別碼()
    {
        using var app = new TestApp();
        var mcp = await app.Mcp();
        var ids = new HashSet<string>();
        for (var i = 0; i < 5; i++)
            Assert.True(Guid.TryParse((string?)(await Call(mcp, "get_context"))["newRequestId"], out var id) && ids.Add(id.ToString()));
    }

    [Theory]
    [InlineData("create_task", """{"title":"x","requestId":"r","dueDate":"2026/12/26"}""", "dueDate")]
    [InlineData("create_task", """{"title":"x","requestId":"r","status":"Unknown"}""", "status")]
    [InlineData("set_task_status", """{"id":"abc","expectedVersion":1,"requestId":"r","status":"Done"}""", "id")]
    [InlineData("update_task", """{"id":1,"expectedVersion":1,"requestId":"r","patch":{"dueDate":"2026/12/26"}}""", "$.dueDate")]
    public async Task 參數錯誤會指出欄位(string tool, string arguments, string field)
    {
        using var app = new TestApp();
        var error = await Call(await app.Mcp(), tool, JsonNode.Parse(arguments), "VALIDATION_FAILED");
        Assert.Contains(field, (string?)error["message"]);
    }

    [Theory]
    [InlineData("no_such")]
    [InlineData("Create_Task")]
    public async Task 未知工具回協定錯誤而非伺服器錯誤(string tool)
    {
        using var app = new TestApp();
        var mcp = await app.Mcp();
        var error = await Assert.ThrowsAsync<ModelContextProtocol.McpProtocolException>(async () => await mcp.CallToolAsync(tool));
        Assert.Equal(ModelContextProtocol.McpErrorCode.InvalidParams, error.ErrorCode);
        Assert.DoesNotContain(app.Logs.Lines, l => l.Contains("執行 MCP 工具時發生未預期的錯誤"));
    }

    [Fact(DisplayName = "A20 REST 與 MCP 讀取結果一致，且跨連線一致")]
    public async Task A20()
    {
        using var app = new TestApp();
        var writer = await app.Mcp();
        var created = await Call(writer, "create_task", new { title = "更新 NAS 憑證", requestId = "r1", status = "Todo", project = "NAS", dueDate = "2026-12-26" });
        var id = (int)created["task"]!["id"]!;
        await Call(writer, "update_task", new { id, expectedVersion = 1, requestId = "r2", patch = new { priority = "High" } });
        await app.Add("等廠商", new { status = "Waiting", dueDate = "2026-12-21" });
        await app.Add("繳費");

        var reader = await app.Mcp(TestApp.Claude);
        async Task Same(string tool, object arguments, string url) =>
            Assert.Equal((await app.Get(url)).ToJsonString(), (await Call(reader, tool, arguments)).ToJsonString());

        await Same("get_task", new { id }, $"/api/tasks/{id}");
        await Same("list_tasks", new { }, "/api/tasks");
        await Same("list_tasks", new { keyword = "憑證", project = "NAS", statuses = new[] { "Todo", "Waiting" }, dueFrom = "2026-12-26", dueTo = "2026-12-26" }, "/api/tasks?project=NAS");
        await Same("list_tasks", new { page = 2, pageSize = 2 }, "/api/tasks?page=2&pageSize=2");
        await Same("get_summary", new { }, "/api/summary");
        await Same("get_summary", new { date = "2026-12-23", range = "Week" }, "/api/summary?date=2026-12-23&range=week");

        var withEvents = await Call(reader, "get_task", new { id, includeEvents = true });
        Assert.Equal((await app.Events(id)).ToJsonString(), withEvents["events"]!.ToJsonString());
        Assert.Null((await Call(reader, "get_task", new { id }))["events"]);
    }

    [Fact(DisplayName = "A19 新增過去的期限仍成功，並附 DUE_IN_PAST")]
    public async Task A19()
    {
        using var app = new TestApp();
        var mcp = await app.Mcp();
        var past = await Call(mcp, "create_task", new { title = "繳費", requestId = "r1", dueDate = "2026-12-21" });
        Assert.Equal(["DUE_IN_PAST"], past["warnings"]!.AsArray().Select(w => (string)w!));
        Assert.Equal("""{"id":1,"version":1,"status":"Inbox","dueDate":"2026-12-21","dueWeekday":"週一"}""",
            new JsonObject(new[] { "id", "version", "status", "dueDate", "dueWeekday" }.Select(f => KeyValuePair.Create(f, past["task"]![f]?.DeepClone())))
                .ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Equal("2026-12-22", (string?)past["serverToday"]);
        Assert.Equal(1, (int)(await app.Task(1))["version"]!);

        Assert.Empty((await Call(mcp, "create_task", new { title = "今天", requestId = "r2", dueDate = "2026-12-22" }))["warnings"]!.AsArray());
        Assert.Empty((await Call(mcp, "create_task", new { title = "此刻", requestId = "r3", dueAt = "2026-12-22T09:00:00+08:00" }))["warnings"]!.AsArray());
        Assert.Equal(["DUE_IN_PAST"], (await Call(mcp, "update_task", new { id = 2, expectedVersion = 1, requestId = "r4", patch = new { dueAt = "2026-12-22T08:59:59+08:00" } }))["warnings"]!.AsArray().Select(w => (string)w!));
        Assert.Empty((await Call(mcp, "set_task_status", new { id = 1, expectedVersion = 1, requestId = "r5", status = "Done" }))["warnings"]!.AsArray());
    }

    [Fact]
    public async Task 寫入工具沿用版本_重送_清除與狀態規則()
    {
        using var app = new TestApp();
        var mcp = await app.Mcp();
        var created = await Call(mcp, "create_task", new
        {
            title = "確認 Linode 費用", requestId = "r1", notes = "備註", project = "主機", status = "Todo", priority = "High",
            dateHint = "下個月", remindHint = "明早八點", reviewDate = "2027-01-01", timeZone = "Asia/Taipei",
            dateHintRecordedOn = "2026-12-20",
        });
        var again = await Call(await app.Mcp(), "create_task", new
        {
            title = "確認 Linode 費用", requestId = "r1", notes = "備註", project = "主機", status = "Todo", priority = "High",
            dateHint = "下個月", remindHint = "明早八點", reviewDate = "2027-01-01", timeZone = "Asia/Taipei",
            dateHintRecordedOn = "2026-12-20",
        });
        Assert.Equal(created.ToJsonString(), again.ToJsonString());
        var task = created["task"]!;
        Assert.Equal(["備註", "主機", "Todo", "High", "下個月", "2026-12-20", "明早八點", "2026-12-22", "2027-01-01"],
            new[] { "notes", "project", "status", "priority", "dateHint", "dateHintRecordedOn", "remindHint", "remindHintRecordedOn", "reviewDate" }.Select(f => (string?)task[f]));

        await Call(mcp, "create_task", new { title = "別的", requestId = "r1" }, "REQUEST_ID_REUSED");
        await Call(mcp, "update_task", new { id = 1, expectedVersion = 9, requestId = "r2", patch = new { notes = "x" } }, "VERSION_CONFLICT");
        await Call(mcp, "update_task", new { id = 1, expectedVersion = 1, requestId = "r3", patch = new { dueDate = (string?)null } }, "VALIDATION_FAILED");
        var updated = await Call(mcp, "update_task", new { id = 1, expectedVersion = 1, requestId = "r4", clearFields = new[] { "dateHint", "reviewDate" } });
        Assert.Null(updated["task"]!["reviewDate"]);
        await Call(mcp, "set_task_status", new { id = 1, expectedVersion = 2, requestId = "r5", status = "Someday" });
        await Call(mcp, "update_task", new { id = 1, expectedVersion = 3, requestId = "r6", patch = new { dueDate = "2026-12-26" } }, "SOMEDAY_DUE_CONFLICT");
        await Call(mcp, "get_task", new { id = 99 }, "TASK_NOT_FOUND");
        var duplicate = await Call(mcp, "create_task", new { title = "確認 Linode 費用", requestId = "r7" });
        Assert.Equal([1], duplicate["possibleDuplicates"]!.AsArray().Select(i => (int)i!));
        Assert.Equal(3, (int)(await app.Task(1))["version"]!);
    }

    [Theory]
    [InlineData("create_task", """{"title":"x","requestId":"r","due":"2026-12-26"}""")]        // 拼錯欄位不可默默遺失
    [InlineData("create_task", """{"title":"x","requestId":"r","dueDate":"2026-02-30"}""")]
    [InlineData("create_task", """{"title":"x","requestId":"r","status":"Someday,Done"}""")]
    [InlineData("create_task", """{"title":"x"}""")]
    [InlineData("create_task", """{"title":"x","requestId":7}""")]
    [InlineData("set_task_status", """{"id":1,"requestId":"r","status":"Done"}""")]
    [InlineData("set_task_status", """{"id":1,"expectedVersion":"abc","requestId":"r","status":"Done"}""")]
    [InlineData("update_task", """{"id":1,"expectedVersion":1,"requestId":"r","patch":{"status":"Done"}}""")]
    [InlineData("update_task", """{"id":1,"expectedVersion":1,"requestId":"r","patch":"x"}""")]
    [InlineData("list_tasks", """{"statuses":["Unknown"]}""")]
    [InlineData("list_tasks", """{"q":"憑證"}""")]
    [InlineData("get_summary", """{"range":"Month"}""")]
    [InlineData("review_tasks", "{}")]
    [InlineData("review_tasks", """{"rule":null}""")]
    [InlineData("review_tasks", """{"rule":"Unknown"}""")]
    [InlineData("review_tasks", """{"rule":"Project"}""")]
    [InlineData("review_tasks", """{"rule":"Inbox","pageSize":101}""")]
    [InlineData("review_tasks", """{"rule":"Inbox","execute":true}""")]
    public async Task 無效參數回_VALIDATION_FAILED_且不寫入(string tool, string arguments)
    {
        using var app = new TestApp();
        await app.Add("繳費");
        await Call(await app.Mcp(), tool, JsonNode.Parse(arguments), "VALIDATION_FAILED");
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM TaskEvents"));
    }

    [Fact]
    public async Task 未預期的錯誤不回傳細節()
    {
        using var app = new TestApp();
        var mcp = await app.Mcp();
        app.Execute("CREATE TRIGGER fail BEFORE INSERT ON TaskEvents BEGIN SELECT RAISE(ABORT, 'secret-detail'); END");
        var error = await Call(mcp, "create_task", new { title = "x", requestId = "r" }, "INTERNAL_ERROR");
        Assert.DoesNotContain("secret-detail", error.ToJsonString());
        Assert.Contains("secret-detail", app.Logs.Text);
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM Tasks"));
    }

    [Fact]
    public async Task MCP_日誌不含_token_與待辦內容()
    {
        using var app = new TestApp();
        var mcp = await app.Mcp();
        await Call(mcp, "create_task", new { title = "機密標題", requestId = "r" });
        await Call(mcp, "create_task", new { title = "機密標題", requestId = "r2", due = "機密" }, "VALIDATION_FAILED");
        await Call(mcp, "create_task", new { title = "機密標題", requestId = "r3", status = "機密" }, "VALIDATION_FAILED");
        await Call(mcp, "list_tasks", new { keyword = "機密" });
        // 除錯等級會記錄完整訊息，正式設定不啟用，因此只檢查 Information 以上
        var lines = app.Logs.Lines.Where(l => !l.StartsWith("Trace ") && !l.StartsWith("Debug ")).ToArray();
        Assert.NotEmpty(lines);
        Assert.DoesNotContain(lines, l => l.Contains("機密") || l.Contains("token-"));
    }
}
