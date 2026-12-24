using System.Net;
using System.Text.Json.Nodes;

namespace NextCueX.Tests;

/// <summary>起始時刻為台北 2026-12-22（週二）09:00。</summary>
public class ReminderTests
{
    const string Tomorrow8 = "2026-12-23T08:00:00+08:00";

    /// <summary>新增提醒並回傳結果。</summary>
    static Task<JsonNode> Remind(TestApp app, int taskId, string at = Tomorrow8, HttpStatusCode expect = HttpStatusCode.Created, string? requestId = null) =>
        app.Send(HttpMethod.Post, "/api/reminders", new { requestId = requestId ?? TestApp.NewId(), taskId, remindAt = at }, expect);

    /// <summary>送出修改，body 不含 requestId 時自動產生。</summary>
    static Task<JsonNode> Change(TestApp app, int id, object body, HttpStatusCode expect = HttpStatusCode.OK)
    {
        var json = System.Text.Json.JsonSerializer.SerializeToNode(body)!.AsObject();
        json.TryAdd("requestId", TestApp.NewId());
        return app.Send(HttpMethod.Patch, $"/api/reminders/{id}", json, expect);
    }

    /// <summary>讀取單筆提醒目前的內容。</summary>
    static async Task<JsonNode> Read(TestApp app, int id = 1) =>
        (await app.Get("/api/reminders?pageSize=100"))["items"]!.AsArray().Single(r => (int)r!["id"]! == id)!;

    /// <summary>所有提醒的狀態，依編號排列。</summary>
    static async Task<string[]> Statuses(TestApp app) =>
        [.. (await app.Get("/api/reminders?pageSize=100"))["items"]!.AsArray().OrderBy(r => (int)r!["id"]!).Select(r => (string)r!["status"]!)];

    /// <summary>將時鐘設到指定時刻並執行一輪排程。</summary>
    static Task At(TestApp app, string time)
    {
        app.Clock.Now = DateTimeOffset.Parse(time);
        return app.Dispatch();
    }

    [Fact]
    public async Task 提醒準時送出一次_內容只有標題_且不影響待辦()
    {
        using var app = TestApp.WithReminders();
        var id = await app.Add("備份", new { status = "Todo", dueDate = "2026-12-26", notes = "機密備註", project = "機密專案" });
        var before = (await app.Task(id)).ToJsonString();
        var created = (await Remind(app, id))["reminder"]!;
        Assert.Equal([Tomorrow8, "週三", "Pending", "備份"], new[] { "remindAt", "remindWeekday", "status", "taskTitle" }.Select(f => (string?)created[f]));

        await At(app, "2026-12-23T07:59:59+08:00");
        Assert.Empty(app.Ntfy.Received);
        await At(app, Tomorrow8);
        await At(app, "2026-12-23T08:00:10+08:00");
        app.Restart();
        await At(app, "2026-12-23T08:30:00+08:00");
        Assert.Equal(["待辦提醒|備份"], app.Ntfy.Messages);
        Assert.DoesNotContain("機密", app.Ntfy.Received[0].ToJsonString());

        var reminder = await Read(app);
        Assert.Equal(("Sent", 1), ((string?)reminder["status"], (int)reminder["version"]!));
        var delivery = Assert.Single(reminder["deliveries"]!.AsArray())!;
        Assert.Equal(("reminder-1-v1", "Sent", 1), ((string?)delivery["key"], (string?)delivery["status"], (int)delivery["attempts"]!));
        Assert.Equal(before, (await app.Task(id)).ToJsonString()[..before.Length]);
    }

    [Fact]
    public async Task 改期不改期限_改期限也不改提醒()
    {
        using var app = TestApp.WithReminders();
        var id = await app.Add("備份", new { status = "Todo", dueDate = "2026-12-26" });
        await Remind(app, id);
        var changed = (await Change(app, 1, new { expectedVersion = 1, remindAt = "2026-12-23T00:30:00Z" }))["reminder"]!;
        Assert.Equal(("2026-12-23T08:30:00+08:00", 2), ((string?)changed["remindAt"], (int)changed["version"]!));
        Assert.Equal(("2026-12-26", 1), ((string?)(await app.Task(id))["dueDate"], (int)(await app.Task(id))["version"]!));
        await app.Patch(id, 1, new { dueDate = "2026-12-30" });
        Assert.Equal("2026-12-23T08:30:00+08:00", (string?)(await Read(app))["remindAt"]);

        await At(app, Tomorrow8);
        Assert.Empty(app.Ntfy.Received);
        await At(app, "2026-12-23T08:30:00+08:00");
        Assert.Equal(["reminder-1-v2"], app.Ntfy.Keys);
    }

    [Fact]
    public async Task 已送出的提醒可延後_並保留先前的投遞紀錄()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        await At(app, Tomorrow8);
        await Change(app, 1, new { expectedVersion = 1, remindAt = "2026-12-23T09:00:00+08:00" });
        await At(app, "2026-12-23T09:00:00+08:00");
        Assert.Equal(["reminder-1-v1", "reminder-1-v2"], app.Ntfy.Keys);
        Assert.Equal(2, (await Read(app))["deliveries"]!.AsArray().Count);
    }

    [Theory]
    [InlineData("Done")]
    [InlineData("Cancelled")]
    public async Task 待辦結束後停用未送的提醒_重開也不恢復(string status)
    {
        using var app = TestApp.WithReminders();
        var id = await app.Add("備份");
        await Remind(app, id);
        await Remind(app, id, "2026-12-24T08:00:00+08:00");
        await Remind(app, await app.Add("別的"));
        await At(app, Tomorrow8);
        app.Ntfy.Received.Clear();

        var result = await app.SetStatus(id, 1, status);
        Assert.Equal([2], result["cancelledReminders"]!.AsArray().Select(r => (int)r!));
        Assert.Equal(["Sent", "Cancelled", "Sent"], await Statuses(app));
        await app.SetStatus(id, 2, "Todo");
        await At(app, "2026-12-24T08:00:00+08:00");
        await At(app, "2026-12-26T08:00:00+08:00");
        Assert.Empty(app.Ntfy.Received);
    }

    [Fact]
    public async Task 取消後不送_已送出者不可取消()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        await Remind(app, 1, "2026-12-23T09:00:00+08:00");
        await Change(app, 1, new { expectedVersion = 1, cancel = true });
        Assert.Equal("REMINDER_NOT_PENDING", (string?)(await Change(app, 1, new { expectedVersion = 2, cancel = true }, HttpStatusCode.Conflict))["code"]);
        await At(app, "2026-12-23T09:00:00+08:00");
        Assert.Equal(["reminder-2-v1"], app.Ntfy.Keys);
        Assert.Equal("REMINDER_NOT_PENDING", (string?)(await Change(app, 2, new { expectedVersion = 1, cancel = true }, HttpStatusCode.Conflict))["code"]);
    }

    [Fact]
    public async Task 相同請求重送只建立一次_舊版本與重複識別碼被拒()
    {
        using var app = TestApp.WithReminders();
        await app.Add("備份");
        var first = await Remind(app, 1, requestId: "r1");
        app.Clock.Now = DateTimeOffset.Parse("2026-12-24T08:00:00+08:00"); // 時間已過仍須回傳原結果
        Assert.Equal(first.ToJsonString(), (await Remind(app, 1, requestId: "r1")).ToJsonString());
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM Reminders"));
        Assert.Equal("REQUEST_ID_REUSED", (string?)(await Remind(app, 1, "2026-12-25T08:00:00+08:00", HttpStatusCode.Conflict, "r1"))["code"]);

        var change = new { requestId = "r2", expectedVersion = 1, remindAt = "2026-12-25T08:00:00+08:00" };
        var changed = await Change(app, 1, change);
        Assert.Equal(changed.ToJsonString(), (await Change(app, 1, change)).ToJsonString());
        Assert.Equal("VERSION_CONFLICT", (string?)(await Change(app, 1, new { expectedVersion = 1, cancel = true }, HttpStatusCode.Conflict))["code"]);
        Assert.Equal(2, (int)(await Read(app))["version"]!);
    }

    [Fact]
    public async Task 無效的提醒全部拒絕()
    {
        using var app = TestApp.WithReminders();
        await app.Add("備份");
        foreach (var at in new[] { "2026-12-23T08:00:00", "2026-12-23", "明早八點", "2026-12-22T09:00:00+08:00", "2026-12-22T08:00:00+08:00" })
            Assert.Equal("VALIDATION_FAILED", (string?)(await Remind(app, 1, at, HttpStatusCode.BadRequest))["code"]);
        await Remind(app, 99, expect: HttpStatusCode.NotFound);
        await app.Send(HttpMethod.Post, "/api/reminders", new { requestId = "x", remindAt = Tomorrow8 }, HttpStatusCode.BadRequest);
        await app.Send(HttpMethod.Post, "/api/reminders", new { taskId = 1, remindAt = Tomorrow8 }, HttpStatusCode.BadRequest);
        await app.Send(HttpMethod.Post, "/api/reminders", new { requestId = "x", taskId = 1, remindAt = Tomorrow8 }, HttpStatusCode.Forbidden, app.As(TestApp.Viewer));
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM Reminders"));

        await Remind(app, 1);
        await Change(app, 1, new { expectedVersion = 1 }, HttpStatusCode.BadRequest);
        await Change(app, 1, new { expectedVersion = 1, cancel = true, remindAt = Tomorrow8 }, HttpStatusCode.BadRequest);
        await Change(app, 1, new { cancel = true }, HttpStatusCode.BadRequest);
        await Change(app, 9, new { expectedVersion = 1, cancel = true }, HttpStatusCode.NotFound);
        await app.SetStatus(1, 1, "Done");
        Assert.Equal("TASK_CLOSED", (string?)(await Remind(app, 1, expect: HttpStatusCode.Conflict))["code"]);
        Assert.Equal("TASK_CLOSED", (string?)(await Change(app, 1, new { expectedVersion = 2, remindAt = Tomorrow8 }, HttpStatusCode.Conflict))["code"]);
    }

    [Fact]
    public async Task 無法連線時重試_恢復後送出並註明原定時間()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        app.Ntfy.Down = true;
        await At(app, Tomorrow8);
        await At(app, "2026-12-23T08:00:59+08:00"); // 尚未到下次重試
        var delivery = (await Read(app))["deliveries"]![0]!;
        Assert.Equal(("Pending", 1, "無法連線"), ((string?)delivery["status"], (int)delivery["attempts"]!, (string?)delivery["lastError"]));
        Assert.Equal(["Pending"], await Statuses(app));
        await At(app, "2026-12-23T08:01:00+08:00");
        Assert.DoesNotContain("NOTIFICATION_FAILING", (await app.Get("/api/status"))["warnings"]!.ToJsonString());
        await At(app, "2026-12-23T08:03:00+08:00");
        Assert.Contains("NOTIFICATION_FAILING", (await app.Get("/api/status"))["warnings"]!.ToJsonString());

        app.Ntfy.Down = false;
        await At(app, "2026-12-23T08:07:00+08:00");
        Assert.Equal(["待辦提醒（原定 12/23 08:00）|備份"], app.Ntfy.Messages);
        delivery = (await Read(app))["deliveries"]![0]!;
        Assert.Equal(("Sent", 4, null), ((string?)delivery["status"], (int)delivery["attempts"]!, (string?)delivery["lastError"]));
        Assert.DoesNotContain("NOTIFICATION_FAILING", (await app.Get("/api/status"))["warnings"]!.ToJsonString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "Pending")]
    [InlineData(HttpStatusCode.TooManyRequests, "Pending")]
    [InlineData(HttpStatusCode.Redirect, "Pending")]
    [InlineData(HttpStatusCode.GatewayTimeout, "Unknown")]
    [InlineData(HttpStatusCode.BadGateway, "Unknown")]
    public async Task 錯誤回應依是否可能已接受分別標示(HttpStatusCode code, string expected)
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        app.Ntfy.Status = code;
        await At(app, Tomorrow8);
        Assert.Equal([expected], await Statuses(app));
        Assert.Equal($"HTTP {(int)code}", (string?)(await Read(app))["deliveries"]![0]!["lastError"]);
    }

    [Fact]
    public async Task 回應遺失時標示結果未知_重送沿用相同序號_後續失敗不改稱未送出()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        app.Ntfy.LoseResponse = true;
        await At(app, Tomorrow8);
        Assert.Equal(["Unknown"], await Statuses(app));

        (app.Ntfy.LoseResponse, app.Ntfy.Down) = (false, true);
        await At(app, "2026-12-23T08:01:00+08:00");
        Assert.Equal(["Unknown"], await Statuses(app));
        Assert.Equal(1, (int)(await app.Get("/api/reminders?status=Unknown"))["total"]!);

        // 超過 24 小時後停止重試，仍為結果未知，不可改列為漏送
        app.Ntfy.Down = false;
        await At(app, "2026-12-24T08:00:01+08:00");
        Assert.Equal(["Unknown"], await Statuses(app));
        Assert.Equal(["reminder-1-v1"], app.Ntfy.Keys);
        Assert.Null((await Read(app))["deliveries"]![0]!["nextAttemptAtUtc"]);
    }

    [Fact]
    public async Task 結果未知後重試成功即為已送出()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        app.Ntfy.LoseResponse = true;
        await At(app, Tomorrow8);
        app.Ntfy.LoseResponse = false;
        app.Restart();
        await At(app, "2026-12-23T08:01:00+08:00");
        Assert.Equal(["reminder-1-v1", "reminder-1-v1"], app.Ntfy.Keys);
        Assert.Equal(["Sent"], await Statuses(app));
    }

    [Fact]
    public async Task 遲不回應時在時限後標示結果未知()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        var arrived = new TaskCompletionSource();
        app.Ntfy.Hang = true;
        app.Ntfy.During = () => { arrived.SetResult(); return Task.CompletedTask; };
        var run = At(app, Tomorrow8);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["Unknown"], await Statuses(app)); // 等待期間其他操作不受阻，且不宣稱已送達
        Assert.Equal(1, app.Clock.Fire(NextCueX.Infrastructure.NtfyNotifier.Timeout));
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("逾時", (string?)(await Read(app))["deliveries"]![0]!["lastError"]);
        Assert.Equal(["Unknown"], await Statuses(app));
    }

    [Fact]
    public async Task 送出途中中斷_重啟後標示結果未知並重送()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        // 直接結束而不記錄結果，與程式被強制終止時留下的資料相同
        app.Ntfy.During = () => throw new InvalidOperationException("模擬程式終止");
        await Assert.ThrowsAsync<InvalidOperationException>(() => At(app, Tomorrow8));
        app.Ntfy.During = null;
        app.Restart();
        Assert.Equal(["Unknown"], await Statuses(app));
        await At(app, "2026-12-23T08:01:00+08:00");
        Assert.Equal(["reminder-1-v1", "reminder-1-v1"], app.Ntfy.Keys);
        Assert.Equal(["Sent"], await Statuses(app));
    }

    [Fact]
    public async Task 送出期間改期_新排程不受舊結果影響()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        app.Ntfy.During = () => Change(app, 1, new { expectedVersion = 1, remindAt = "2026-12-23T10:00:00+08:00" });
        await At(app, Tomorrow8);
        app.Ntfy.During = null;
        Assert.Equal(["Pending"], await Statuses(app));
        await At(app, "2026-12-23T10:00:00+08:00");
        Assert.Equal(["reminder-1-v1", "reminder-1-v2"], app.Ntfy.Keys);
        Assert.Equal(["Sent"], await Statuses(app));
    }

    [Fact]
    public async Task 結果未知期間完成待辦_停止重試()
    {
        using var app = TestApp.WithReminders();
        var id = await app.Add("備份");
        await Remind(app, id);
        app.Ntfy.LoseResponse = true;
        await At(app, Tomorrow8);
        await app.SetStatus(id, 1, "Done");
        app.Ntfy.LoseResponse = false;
        await At(app, "2026-12-23T08:10:00+08:00");
        Assert.Single(app.Ntfy.Received);
        Assert.Equal(["Unknown"], await Statuses(app));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Cancelled", "Stopped")] // 確定沒送出，因此可視為已停用
    [InlineData(HttpStatusCode.GatewayTimeout, "Unknown", "Unknown")]
    [InlineData(HttpStatusCode.OK, "Sent", "Sent")]
    public async Task 送出途中完成待辦_依結果記錄_重開後不再送(HttpStatusCode code, string reminder, string delivery)
    {
        using var app = TestApp.WithReminders();
        var id = await app.Add("備份");
        await Remind(app, id);
        app.Ntfy.Status = code;
        app.Ntfy.During = () => app.SetStatus(id, 1, "Done");
        await At(app, Tomorrow8);
        (app.Ntfy.During, app.Ntfy.Status) = (null, HttpStatusCode.OK);
        await app.SetStatus(id, 2, "Todo");
        await At(app, "2026-12-23T08:30:00+08:00");
        await At(app, "2026-12-25T08:00:00+08:00");
        Assert.Single(app.Ntfy.Received);
        Assert.Equal([reminder], await Statuses(app));
        Assert.Equal(delivery, (string?)(await Read(app))["deliveries"]![0]!["status"]);
    }

    [Theory]
    [InlineData(true, "Unknown")]
    [InlineData(false, "Cancelled")]
    public async Task 等待重試時完成後立刻重開_舊提醒不再送(bool lost, string expected)
    {
        using var app = TestApp.WithReminders();
        var id = await app.Add("備份");
        await Remind(app, id);
        (app.Ntfy.LoseResponse, app.Ntfy.Down) = (lost, !lost);
        await At(app, Tomorrow8);
        (app.Ntfy.LoseResponse, app.Ntfy.Down) = (false, false);
        app.Ntfy.Received.Clear();
        await app.SetStatus(id, 1, "Done");
        await app.SetStatus(id, 2, "Todo");
        await At(app, "2026-12-23T08:30:00+08:00");
        await At(app, "2026-12-25T08:00:00+08:00");
        Assert.Empty(app.Ntfy.Received);
        Assert.Equal([expected], await Statuses(app));
    }

    [Fact]
    public async Task 停用通知後不再警告重試失敗()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        app.Ntfy.Down = true;
        foreach (var time in new[] { "08:00", "08:01", "08:03" })
            await At(app, $"2026-12-23T{time}:00+08:00");
        Assert.Contains("NOTIFICATION_FAILING", (await app.Get("/api/status"))["warnings"]!.ToJsonString());
        app.Settings = [];
        app.Restart();
        Assert.DoesNotContain("NOTIFICATION_FAILING", (await app.Get("/api/status"))["warnings"]!.ToJsonString());
    }

    [Fact]
    public async Task 重啟後補送_24_小時內的提醒_更早的合併通知一次()
    {
        using var app = TestApp.WithReminders(); // 早報與週報皆為預設關閉
        foreach (var (title, at) in new[]
        {
            ("太早一", "2026-12-23T08:00:00+08:00"), ("太早二", "2026-12-23T11:59:59+08:00"), ("已完成", "2026-12-23T09:00:00+08:00"),
            ("剛好", "2026-12-23T12:00:00+08:00"), ("稍早", "2026-12-24T11:00:00+08:00"), ("未到", "2026-12-24T13:00:00+08:00"),
        })
            await Remind(app, await app.Add(title), at);
        await app.SetStatus(3, 1, "Done");

        app.Restart();
        await At(app, "2026-12-24T12:00:00+08:00");
        Assert.Equal(["Missed", "Missed", "Cancelled", "Sent", "Sent", "Pending"], await Statuses(app));
        Assert.Equal(
        [
            "待辦提醒（原定 12/23 12:00）|剛好", "待辦提醒（原定 12/24 11:00）|稍早", "漏送的提醒 2 筆|・12/23 08:00 太早一\n・12/23 11:59 太早二",
        ], app.Ntfy.Messages.Order());

        app.Restart();
        await At(app, "2026-12-24T12:30:00+08:00");
        Assert.Equal(3, app.Ntfy.Received.Count);
        Assert.Equal(2, (int)(await app.Get("/api/reminders?status=Missed"))["total"]!);
        Assert.Equal(["Sent"], (await Read(app))["deliveries"]!.AsArray().Select(d => (string)d!["status"]!));
    }

    [Theory]
    [InlineData(false, "漏送的提醒 1 筆|・12/23 08:00 乙")]
    [InlineData(true, null)]
    public async Task 漏送通知送出前已結束的待辦不列入(bool closeAll, string? expected)
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("甲"));
        await Remind(app, await app.Add("乙"));
        app.Ntfy.Down = true;
        await At(app, "2026-12-25T08:00:00+08:00");
        Assert.Equal(["Missed", "Missed"], await Statuses(app));
        await app.SetStatus(1, 1, "Done");
        if (closeAll)
            await app.SetStatus(2, 1, "Done");
        app.Ntfy.Down = false;
        await At(app, "2026-12-25T08:01:00+08:00");
        Assert.Equal(expected is null ? [] : [expected], app.Ntfy.Messages);
    }

    [Fact]
    public async Task 通知服務長時間中斷_恢復後漏送只合併成一則()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("甲"));
        await Remind(app, await app.Add("乙"), "2026-12-23T20:00:00+08:00");
        app.Ntfy.Down = true;
        for (var time = DateTimeOffset.Parse(Tomorrow8); time < DateTimeOffset.Parse("2026-12-25T08:00:00+08:00"); time = time.AddMinutes(30))
        {
            app.Clock.Now = time;
            await app.Dispatch();
        }
        Assert.Equal(["Missed", "Missed"], await Statuses(app));
        app.Ntfy.Down = false;
        await At(app, "2026-12-25T08:00:00+08:00");
        await At(app, "2026-12-25T09:00:00+08:00");
        Assert.Equal(["漏送的提醒 2 筆|・12/23 08:00 甲\n・12/23 20:00 乙"], app.Ntfy.Messages);
        // 兩筆提醒各一次，合併通知一次
        Assert.Equal(3, app.Sql<int>("SELECT COUNT(*) FROM Deliveries"));
        Assert.Equal(2, app.Sql<int>("SELECT COUNT(*) FROM Deliveries WHERE Status='Stopped'"));
    }

    [Fact]
    public async Task 依待辦_狀態與日期查詢()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("甲"), "2026-12-24T00:00:00+08:00");
        await Remind(app, await app.Add("乙"), "2026-12-24T23:59:59+08:00");
        await Remind(app, 1, "2026-12-25T00:00:00+08:00");
        await Change(app, 3, new { expectedVersion = 1, cancel = true });
        async Task<int[]> Ids(string query) => [.. (await app.Get("/api/reminders?" + query))["items"]!.AsArray().Select(r => (int)r!["id"]!)];
        Assert.Equal(new[] { 1, 3 }, await Ids("taskId=1"));
        Assert.Equal(new[] { 3 }, await Ids("status=Cancelled"));
        Assert.Equal(new[] { 1, 2, 3 }, await Ids("status=Cancelled&status=Pending"));
        Assert.Equal(new[] { 1, 2 }, await Ids("from=2026-12-24&to=2026-12-24"));
        Assert.Equal(new[] { 2 }, await Ids("page=2&pageSize=1"));
        await app.Get("/api/reminders?status=Unknown,Missed", HttpStatusCode.BadRequest);
        await app.Get("/api/reminders?from=2026-12-25&to=2026-12-24", HttpStatusCode.BadRequest);
        await app.Get("/api/reminders?pageSize=101", HttpStatusCode.BadRequest);
        await app.Get("/api/deliveries?status=Nope", HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task 啟用後只列出提醒原話_確認前不建立()
    {
        using var app = new TestApp();
        await app.Add("備份", new { remindHint = "明早八點", remindHintRecordedOn = "2026-12-20" });
        await app.Add("已結束", new { remindHint = "晚上" });
        await app.SetStatus(2, 1, "Done");
        await app.Add("沒有原話");
        app.Settings = [("NextCueX:Ntfy:Url", "http://ntfy"), ("NextCueX:Ntfy:Topic", "todo"), ("NextCueX:Ntfy:Token", FakeNtfy.Token)];
        app.Restart();
        await app.Dispatch();
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM Reminders"));
        var hint = Assert.Single((await app.Get("/api/reminders"))["unscheduledHints"]!.AsArray())!;
        Assert.Equal("""{"taskId":1,"title":"備份","remindHint":"明早八點","recordedOn":"2026-12-20"}""",
            hint.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

        await Remind(app, 1);
        Assert.Empty((await app.Get("/api/reminders"))["unscheduledHints"]!.AsArray());
        Assert.Equal("明早八點", (string?)(await app.Task(1))["remindHint"]);
    }

    [Fact]
    public async Task 未設定通知管道時不可建立_但可查詢與取消()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        app.Settings = [];
        app.Restart();
        Assert.Equal("REMINDERS_DISABLED", (string?)(await Remind(app, 1, expect: HttpStatusCode.Conflict))["code"]);
        Assert.Equal("REMINDERS_DISABLED", (string?)(await Change(app, 1, new { expectedVersion = 1, remindAt = Tomorrow8 }, HttpStatusCode.Conflict))["code"]);
        await Change(app, 1, new { expectedVersion = 1, cancel = true });
        Assert.Equal(["Cancelled"], await Statuses(app));
    }

    [Theory]
    [InlineData("Url", "ntfy")]
    [InlineData("Url", "ftp://ntfy")]
    [InlineData("Url", "http://ntfy/todo")]
    [InlineData("Topic", "")]
    [InlineData("Topic", "待辦")]
    [InlineData("Token", "")]
    public void 通知設定不完整時拒絕啟動(string field, string value)
    {
        var settings = new Dictionary<string, string> { ["Url"] = "http://ntfy", ["Topic"] = "todo", ["Token"] = "t", [field] = value };
        var error = TestApp.StartupFailure([("NextCueX:Clients:0:Name", "a"), ("NextCueX:Clients:0:Token", TestApp.ChatGpt.Token), ("NextCueX:Clients:0:Access", "ReadWrite"),
            .. settings.Select(s => ($"NextCueX:Ntfy:{s.Key}", s.Value))]);
        Assert.Contains($"NextCueX:Ntfy:{field}", error.Message);
    }

    [Fact]
    public void 摘要沒有通知管道時拒絕啟動()
    {
        var error = TestApp.StartupFailure(("NextCueX:Clients:0:Name", "a"), ("NextCueX:Clients:0:Token", TestApp.ChatGpt.Token),
            ("NextCueX:Clients:0:Access", "ReadWrite"), ("NextCueX:Summary:Daily", "true"));
        Assert.Contains("早報", error.Message);
    }

    [Fact]
    public async Task 早報與週報預設關閉()
    {
        using var app = TestApp.WithReminders();
        await app.Add("備份");
        await At(app, "2026-12-27T08:00:00+08:00"); // 週日
        await At(app, "2026-12-27T20:00:00+08:00");
        Assert.Empty(app.Ntfy.Received);
    }

    [Fact]
    public async Task 早報每日八點一次_只含標題_可單獨開關()
    {
        using var app = TestApp.WithReminders(("NextCueX:Summary:Daily", "true"));
        await app.Add("逾期的事", new { dueDate = "2026-12-22", notes = "機密備註" });
        await app.Add("今天的事", new { dueDate = "2026-12-23" });
        await app.Add("以後的事", new { dueDate = "2026-12-24" });
        for (var i = 1; i <= 7; i++)
            await app.Add($"雜事{i}");
        await At(app, "2026-12-23T07:59:59+08:00");
        Assert.Empty(app.Ntfy.Received);
        await At(app, "2026-12-23T08:00:00+08:00");
        app.Restart();
        await At(app, "2026-12-23T08:10:00+08:00");
        Assert.Equal(["早報 12/23 週三|【逾期】1 筆\n・逾期的事\n【期間內到期】1 筆\n・今天的事\n【無期限】7 筆\n・雜事1\n・雜事2\n・雜事3\n・雜事4\n・雜事5\n…另有 2 筆"], app.Ntfy.Messages);
        await At(app, "2026-12-24T08:00:00+08:00");
        await At(app, "2026-12-27T20:00:00+08:00"); // 週日晚上，週報未開啟
        Assert.Equal(["daily-2026-12-23", "daily-2026-12-24"], app.Ntfy.Keys);
        Assert.Equal(["Daily", "Daily"], (await app.Get("/api/deliveries?status=Sent")).AsArray().Select(d => (string)d!["kind"]!));

        app.Settings = [.. app.Settings.Where(s => s.Key != "NextCueX:Summary:Daily")];
        app.Restart();
        await At(app, "2026-12-28T08:00:00+08:00");
        Assert.Equal(2, app.Ntfy.Received.Count);
    }

    [Fact]
    public async Task 週報週日晚上八點送出下週事項()
    {
        using var app = TestApp.WithReminders(("NextCueX:Summary:Weekly", "true"));
        await app.Add("下週日", new { dueDate = "2027-01-03" });
        await app.Add("下下週一", new { dueDate = "2027-01-04" });
        await At(app, "2026-12-26T20:00:00+08:00"); // 週六
        await At(app, "2026-12-27T19:59:59+08:00");
        Assert.Empty(app.Ntfy.Received);
        await At(app, "2026-12-27T20:00:00+08:00");
        await At(app, "2026-12-27T21:00:00+08:00");
        Assert.Equal(["週報 12/28–1/3|【期間內到期】1 筆\n・下週日"], app.Ntfy.Messages);
    }

    [Fact]
    public async Task 摘要錯過四小時就略過_沒有事項時如實說明()
    {
        using var app = TestApp.WithReminders(("NextCueX:Summary:Daily", "true"));
        await At(app, "2026-12-23T12:00:00+08:00");
        Assert.Empty(app.Ntfy.Received);
        app.Ntfy.Down = true;
        await At(app, "2026-12-24T11:59:00+08:00");
        app.Ntfy.Down = false;
        await At(app, "2026-12-24T12:00:00+08:00"); // 重試時已超過時段
        Assert.Empty(app.Ntfy.Received);
        Assert.Equal("Stopped", (string?)(await app.Get("/api/deliveries"))[0]!["status"]);
        await At(app, "2026-12-25T08:00:00+08:00");
        Assert.Equal(["早報 12/25 週五|目前沒有待處理的事項"], app.Ntfy.Messages);
    }

    [Fact]
    public async Task 過長的標題截斷後仍送出()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add(string.Concat(Enumerable.Repeat("👨‍👩‍👧‍👦", 200))));
        await At(app, Tomorrow8);
        var message = (string)app.Ntfy.Received[0]["message"]!;
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(message), 2400, 2500);
        Assert.EndsWith("…", message);
        Assert.DoesNotContain('\uFFFD', message);
    }

    [Fact]
    public async Task 背景排程會執行_發生錯誤也不停止()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("備份"));
        app.Clock.Now = DateTimeOffset.Parse(Tomorrow8);
        app.Execute("ALTER TABLE Deliveries RENAME TO Broken");
        await Until(() => app.Logs.Lines.Any(l => l.StartsWith("Error 檢查通知時發生錯誤")));
        app.Execute("ALTER TABLE Broken RENAME TO Deliveries");
        await Until(() => app.Ntfy.Received.Count == 1);
        await app.Get("/api/tasks");

        // 重複觸發排程的計時器，直到條件成立
        async Task Until(Func<bool> done)
        {
            for (var i = 0; i < 200 && !done(); i++)
            {
                app.Clock.Fire(TimeSpan.FromSeconds(10));
                await Task.Delay(25);
            }
            Assert.True(done());
        }
    }

    [Fact]
    public async Task 日誌不含標題與憑證()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("機密標題"));
        app.Ntfy.Status = HttpStatusCode.Forbidden;
        await At(app, Tomorrow8);
        app.Ntfy.Status = HttpStatusCode.OK;
        await At(app, "2026-12-23T08:01:00+08:00");
        var lines = app.Logs.Lines.Where(l => !l.StartsWith("Trace ") && !l.StartsWith("Debug ")).ToArray();
        Assert.Contains(lines, l => l.Contains("通知未送出：reminder-1-v1，第 1 次，HTTP 403"));
        Assert.Contains(lines, l => l.Contains("通知已送出：reminder-1-v1"));
        Assert.DoesNotContain(lines, l => l.Contains("機密") || l.Contains(FakeNtfy.Token));
    }

    [Fact]
    public async Task 永久清除會一併刪除提醒與投遞紀錄()
    {
        using var app = TestApp.WithReminders();
        await Remind(app, await app.Add("機密標題"));
        await Remind(app, await app.Add("保留"));
        await At(app, Tomorrow8);
        app.Stop();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); // 測試與服務同一程序，須先釋放連線
        Assert.Equal(0, app.Admin(["purge", "1"], "1\n").Code);
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM Reminders"));
        Assert.Equal(1, app.Sql<int>("SELECT COUNT(*) FROM Deliveries"));
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM RequestRecords WHERE ResponseJson LIKE '%機密標題%'"));
        Assert.Equal(2, app.Sql<int>("SELECT COUNT(*) FROM RequestRecords"));
    }
}
