using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Playwright;
using NextCueX.Core;

namespace NextCueX.Tests;

/// <summary>量測結果與預期不符。訊息會寫入報告，只可包含數量、編號與欄位名稱。</summary>
public sealed class GrowthMismatch(string message, bool aborts = false) : Exception(message)
{
    /// <summary>整組結果都不可信，不再繼續。</summary>
    public bool Aborts => aborts;
}

/// <summary>
/// 依實際送出的請求數決定要等多久，讓任何一分鐘都不超過服務的額度。服務的限流維持原樣。
/// 以稍長於一分鐘的滑動區間計算，不需要知道服務的計數從何時開始。
/// </summary>
public sealed class GrowthThrottle(int limit = 120)
{
    static readonly TimeSpan Window = TimeSpan.FromSeconds(61);
    readonly Queue<(TimeSpan At, int Count)> _sent = new();

    /// <summary>再送出指定數量前須等待的時間。</summary>
    public TimeSpan WaitFor(int count, TimeSpan now)
    {
        while (_sent.TryPeek(out var oldest) && oldest.At + Window <= now)
            _sent.Dequeue();
        var (used, wait) = (_sent.Sum(s => s.Count), TimeSpan.Zero);
        foreach (var (at, sent) in _sent.TakeWhile(_ => used + count > limit))
            (used, wait) = (used - sent, at + Window - now);
        return wait;
    }

    /// <summary>記錄實際送出的數量，時間取操作結束時，估計才不會過早釋出。</summary>
    public void Sent(int count, TimeSpan now) => _sent.Enqueue((now, count));
}

/// <summary>對已寫入假資料的服務逐項量測。先讀取與開啟手機頁，最後才寫入，讀取的結果才不會受影響。</summary>
public sealed class GrowthMeasure(TestApp app, GrowthData data, int warmup = GrowthMeasure.Warmup, int samples = GrowthMeasure.Samples, int limit = 120, int pageTimeoutMs = 30_000)
{
    /// <summary>計時方式或操作內容改變時遞增，舊報告才不會被拿來直接比較。</summary>
    public const int Version = 1;

    public const int Warmup = 3;
    public const int Samples = 30;
    const int MaxPages = 5;
    const string WrittenNotes = "量測時寫入的備註";
    const string Http = "HTTP 單次往返，由送出到收完本文";
    const string Page = "由觸發到最後一個 API 回應收完，且清單與提醒都已更新";

    /// <summary>所有操作與測量範圍。缺少任何一項都不是完整的報告。</summary>
    public static readonly IReadOnlyDictionary<string, string> Scopes = new Dictionary<string, string>
    {
        ["summary-day"] = $"{Http}；當日摘要",
        ["summary-week"] = $"{Http}；本週摘要",
        ["list-first"] = $"{Http}；全部待辦第 1 頁，每頁 50 筆",
        ["list-last"] = $"{Http}；全部待辦最後一頁",
        ["search-chinese"] = $"{Http}；中文關鍵字",
        ["search-symbol"] = $"{Http}；含百分比符號的關鍵字",
        ["search-none"] = $"{Http}；沒有結果的關鍵字",
        ["events"] = $"{Http}；歷程最多的一筆待辦",
        ["reminders-pending"] = $"{Http}；等待送出的提醒第 1 頁，每頁 100 筆",
        ["reminders-sent-last"] = $"{Http}；已送出的提醒最後一頁",
        ["mobile-first"] = $"{Page}；全新瀏覽器開啟「今天」，不使用快取",
        ["mobile-refresh"] = $"{Page}；搜尋分頁展開至多 {MaxPages} 頁後切回前景",
        ["write"] = $"{Http}；修改備註，每次不同待辦",
        ["replay"] = $"{Http}；以相同請求識別碼重送一次",
    };

    static readonly string[] SummaryGroups = ["waiting", "overdue", "dueInPeriod", "inProgress", "review", "noDue"];

    readonly List<GrowthOperation> _operations = [];
    readonly List<string> _failures = [];
    readonly Dictionary<string, GrowthThrottle> _throttles = new() { ["api"] = new(limit), ["phone"] = new(limit) };
    readonly long _started = Stopwatch.GetTimestamp();

    sealed record Sample(double Ms, int Requests, long Bytes);

    /// <summary>取得目前的量測條件，不含主機名稱。</summary>
    public static GrowthConditions Conditions(int seed, string browser, int warmup = Warmup, int samples = Samples) => new(
        GrowthData.Version, Version, seed, warmup, samples,
        File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name"))?.Split(':', 2)[1].Trim() ?? "unknown",
        Environment.ProcessorCount, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, $"{RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}",
        RuntimeInformation.FrameworkDescription, GCSettings.IsServerGC ? "server" : "workstation", $"Chromium {browser}");

    /// <summary>寫入假資料、核對筆數，再量測全部操作。</summary>
    public static async Task<GrowthGroup> RunAsync(TestApp app, GrowthSize size, int seed, IBrowser browser)
    {
        var watch = Stopwatch.StartNew();
        var data = GrowthData.Seed(app.DatabasePath, size, seed, app.Clock.Now);
        return await new GrowthMeasure(app, data).RunAsync(browser, watch.Elapsed.TotalMilliseconds);
    }

    /// <summary>量測全部操作。不符的項目記為失敗並繼續，遇到限流則整組作廢。</summary>
    public async Task<GrowthGroup> RunAsync(IBrowser browser, double seedMs = 0)
    {
        app.Execute("PRAGMA wal_checkpoint(TRUNCATE)");
        var seeded = new FileInfo(app.DatabasePath).Length;
        // 建置資料用到的記憶體與服務無關，先釋放並重設峰值
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        var seedPeak = Peak();
        File.WriteAllText("/proc/self/clear_refs", "5");

        var load = Load();
        var writes = new List<(int Id, int Version, object Body, string Response)>();
        try
        {
            await Check("筆數", () => { CheckRows(0); return Task.CompletedTask; });
            await Summary("summary-day", "", 0);
            await Summary("summary-week", "?range=week", (7 - (int)app.Clock.Now.DayOfWeek) % 7);
            var pages = (data.Size.Tasks + 49) / 50;
            await List("list-first", "page=1", data.Listed(), 1);
            await List("list-last", $"page={pages}", data.Listed(), pages);
            await List("search-chinese", $"q={Uri.EscapeDataString(GrowthData.ChineseKeyword)}", data.Found(GrowthData.ChineseKeyword), 1);
            await List("search-symbol", $"q={Uri.EscapeDataString(GrowthData.SymbolKeyword)}", data.Found(GrowthData.SymbolKeyword), 1);
            await List("search-none", $"q={Uri.EscapeDataString(GrowthData.MissingKeyword)}", [], 1);
            await Events();
            await Reminders("reminders-pending", ReminderStatus.Pending, _ => 1);
            await Reminders("reminders-sent-last", ReminderStatus.Sent, total => (total + 99) / 100);
            await Check("mobile-first", () => MobileFirst(browser));
            await Check("mobile-refresh", () => MobileRefresh(browser));
            await Write(writes);
            await Replay(writes);
            await Check("寫入核對", () => { CheckWrites(writes); return Task.CompletedTask; });
        }
        catch (GrowthMismatch error) when (error.Aborts)
        {
            // 原因已由 Check 記錄，其餘操作不再執行
        }
        return new(data.Size.Name, data.Rows, data.Fingerprint, Math.Round(seedMs), seedPeak, Peak(), seeded, new FileInfo(app.DatabasePath).Length,
            new FileInfo($"{app.DatabasePath}-wal") is { Exists: true } wal ? wal.Length : 0, data.TableBytes, [load, Load()], _operations, _failures);
    }

    // 程序自啟動或上次重設以來的峰值工作集。
    static long Peak()
    {
        using var process = Process.GetCurrentProcess();
        return process.PeakWorkingSet64;
    }

    // 主機最近一分鐘的平均負載，用來判斷量測期間是否有其他工作。
    static double Load() => double.Parse(File.ReadAllText("/proc/loadavg").Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);

    // 執行一項並記錄失敗，讓其他項目仍可輸出部分結果。未預期的例外只留型別，訊息可能帶有回應內容。
    async Task Check(string key, Func<Task> run)
    {
        try
        {
            await run();
        }
        catch (GrowthMismatch error)
        {
            _failures.Add($"{key}：{error.Message}");
            if (error.Aborts)
                throw;
        }
        catch (Exception error)
        {
            _failures.Add($"{key}：{error.GetType().Name}");
        }
    }

    // 預熱後重複量測。每次操作前先預留請求額度，等待另外累計。
    async Task Measure(string key, string client, int requests, Func<int, Task<Sample>> run)
    {
        var (results, waited) = (new List<Sample>(), 0d);
        for (var index = 0; index < warmup + samples; index++)
        {
            var wait = await Reserve(client, requests);
            Sample sample;
            try
            {
                sample = await run(index);
            }
            finally
            {
                // 失敗時也可能已送出，仍須計入額度，後續操作才不會誤觸限流
                _throttles[client].Sent(requests, Stopwatch.GetElapsedTime(_started));
            }
            waited += wait.TotalMilliseconds;
            if (index >= warmup)
                results.Add(sample);
        }
        var times = results.Select(s => Math.Round(s.Ms, 3)).ToArray();
        _operations.Add(new(key, Scopes[key], GrowthReport.Percentile(times, 50), GrowthReport.Percentile(times, 95), times.Min(), times.Max(),
            GrowthReport.Percentile(results.Select(s => (double)s.Requests), 50), GrowthReport.Percentile(results.Select(s => (double)s.Bytes), 50), Math.Round(waited), times));
    }

    // 等到額度足夠。
    async Task<TimeSpan> Reserve(string client, int requests)
    {
        var wait = _throttles[client].WaitFor(requests, Stopwatch.GetElapsedTime(_started));
        await Task.Delay(wait);
        return wait;
    }

    // 送出一個請求並計時，計時結束後才解析內容。
    async Task<(Sample Sample, string Body)> Send(HttpMethod method, string url, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        var start = Stopwatch.GetTimestamp();
        using var response = await app.Http.SendAsync(request);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        RequireOk((int)response.StatusCode);
        return (new(elapsed, 1, bytes.Length), System.Text.Encoding.UTF8.GetString(bytes));
    }

    // 遇到限流代表節流估計有誤，整組的延遲都不可信。
    static void RequireOk(int status)
    {
        if (status == (int)HttpStatusCode.TooManyRequests)
            throw new GrowthMismatch("遇到限流（429），整組結果無效", aborts: true);
        if (status != (int)HttpStatusCode.OK)
            throw new GrowthMismatch($"狀態碼為 {status}");
    }

    // 讀取類操作：每個樣本都核對內容。
    Task Read(string key, string url, Action<JsonNode> verify) => Check(key, () => Measure(key, "api", 1, async _ =>
    {
        var (sample, body) = await Send(HttpMethod.Get, url);
        verify(JsonNode.Parse(body)!);
        return sample;
    }));

    // 核對編號與次序。
    static void Same(string what, IEnumerable<int> expected, IEnumerable<int> actual)
    {
        var (left, right) = (expected.ToArray(), actual.ToArray());
        if (!left.SequenceEqual(right))
            throw new GrowthMismatch($"{what}的內容或次序不符，預期 {left.Length} 筆，實際 {right.Length} 筆");
    }

    // 核對數量。
    static void Same(string what, int expected, int actual)
    {
        if (expected != actual)
            throw new GrowthMismatch($"{what}應為 {expected}，實際為 {actual}");
    }

    // 依回應的次序取出編號。
    static IEnumerable<int> Ids(JsonNode? items, string field = "id") => items!.AsArray().Select(i => (int)i![field]!);

    // 摘要須逐組相符，沒有預期的組別應為空。
    Task Summary(string key, string query, int days)
    {
        var expected = data.Summary(days);
        return Read(key, $"/api/summary{query}", body =>
        {
            var groups = body["groups"]!.AsArray();
            if (!groups.Select(g => (string)g!["group"]!).SequenceEqual(SummaryGroups))
                throw new GrowthMismatch("摘要的組別或次序不符");
            foreach (var group in groups)
            {
                var ids = expected.GetValueOrDefault((string)group!["group"]!) ?? [];
                Same($"{group["group"]} 組", ids, Ids(group["items"]));
                Same($"{group["group"]} 組的件數", ids.Length, (int)group["count"]!);
            }
        });
    }

    // 清單須符合總數與該頁的次序。
    Task List(string key, string query, int[] expected, int page) => Read(key, $"/api/tasks?{query}&pageSize=50", body =>
    {
        Same("總數", expected.Length, (int)body["total"]!);
        Same("該頁", expected.Skip((page - 1) * 50).Take(50), Ids(body["items"]));
    });

    // 歷程版本須由 1 連續遞增。
    Task Events()
    {
        var task = data.Tasks.MaxBy(t => t.Version)!;
        return Read("events", $"/api/tasks/{task.Id}/events", body => Same("歷程版本", Enumerable.Range(1, task.Version), Ids(body["events"], "version")));
    }

    // 提醒須符合總數、次序、投遞關聯與未設定提醒的原話。
    Task Reminders(string key, ReminderStatus status, Func<int, int> pageOf)
    {
        var expected = data.Reminders(status);
        var page = pageOf(expected.Length);
        var items = expected.Skip((page - 1) * 100).Take(100).ToArray();
        return Read(key, $"/api/reminders?status={status}&pageSize=100&page={page}", body =>
        {
            Same("總數", expected.Length, (int)body["total"]!);
            Same("該頁", items.Select(r => r.Id), Ids(body["items"]));
            Same("所屬待辦", items.Select(r => r.TaskId), Ids(body["items"], "taskId"));
            Same("投遞紀錄", status == ReminderStatus.Pending ? 0 : items.Length, body["items"]!.AsArray()
                .Count(i => i!["deliveries"] is JsonArray { Count: 1 } list && (string)list[0]!["key"]! == $"reminder-{i["id"]}-v1"));
            Same("未設定提醒的原話", data.Hints.Order(), Ids(body["unscheduledHints"], "taskId"));
        });
    }

    // 建立已登入的手機尺寸瀏覽環境，時鐘與服務一致。
    async Task<IPage> OpenPhone(IBrowser browser)
    {
        var context = await browser.NewContextAsync(new() { ViewportSize = new() { Width = 390, Height = 844 }, HasTouch = true, IsMobile = true, Locale = "zh-TW", TimezoneId = "Asia/Taipei" });
        context.SetDefaultTimeout(pageTimeoutMs);
        await context.AddInitScriptAsync($"localStorage.setItem('token', '{TestApp.Phone.Token}')");
        var page = await context.NewPageAsync();
        await page.Clock.SetFixedTimeAsync(app.Clock.Now.UtcDateTime);
        return page;
    }

    // 手機頁載入一次預期的請求數：固定五項、搜尋各頁，以及逐頁查到畫面所需的提醒。
    int RequestsFor(IReadOnlyCollection<int> rows, int searchPages)
    {
        var (pending, pages) = (data.Reminders(ReminderStatus.Pending), 1);
        while (pages * 100 < pending.Length && rows.Except(pending.Take(pages * 100).Select(r => r.TaskId)).Any())
            pages++;
        return 5 + searchPages + pages;
    }

    // 觸發一次載入，等到預期的請求都收完且畫面更新。之後再確認沒有多餘的請求，內容也相符。
    async Task<Sample> Load(IPage page, int[] rows, int expected, Func<Task> trigger)
    {
        var (started, finished) = (new List<IRequest>(), 0);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        static bool IsApi(IRequest request) => new Uri(request.Url).AbsolutePath.StartsWith("/api/");
        IRequest[] Requests() { lock (started) return [.. started]; }
        void Started(object? _, IRequest request) { lock (started) if (IsApi(request)) started.Add(request); }
        void Finished(object? _, IRequest request) { lock (started) if (IsApi(request) && ++finished == expected) done.TrySetResult(); }
        // 遭拒後畫面不會符合預期，立即結束等待，才能指出真正的原因
        void Responded(object? _, IResponse response) { if (IsApi(response.Request) && !response.Ok) done.TrySetResult(); }
        page.Request += Started;
        page.RequestFinished += Finished;
        page.Response += Responded;
        page.RequestFailed += Finished;
        try
        {
            var start = Stopwatch.GetTimestamp();
            await trigger();
            // 次數不足時不再等，由後面的核對指出實際次數
            await Task.WhenAny(done.Task, Task.Delay(pageTimeoutMs));
            var refused = Requests().FirstOrDefault(r => r.ExistingResponse is { Ok: false });
            if (refused is not null)
                RequireOk(refused.ExistingResponse!.Status);
            if (done.Task.IsCompleted)
                await page.WaitForFunctionAsync("""
                    count => {
                        const rows = document.querySelectorAll('#list [data-id]');
                        return rows.length === count && !document.querySelector('#list [data-stale]')
                            && ![...document.querySelectorAll('#list .remind')].some(node => node.textContent === '提醒尚未確認');
                    }
                    """, rows.Length);
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            await Task.Delay(100);

            var requests = Requests();
            foreach (var request in requests)
                RequireOk((await request.ResponseAsync())?.Status ?? throw new GrowthMismatch($"連線中斷（{request.Failure}）"));
            Same("請求數", expected, requests.Length);
            Same("畫面", rows, await page.EvaluateAsync<int[]>("[...document.querySelectorAll('#list [data-id]')].map(row => Number(row.dataset.id))"));
            var bytes = 0L;
            foreach (var request in requests)
                bytes += (await request.SizesAsync()).ResponseBodySize;
            return new(elapsed, requests.Length, bytes);
        }
        finally
        {
            page.Request -= Started;
            page.RequestFinished -= Finished;
            page.Response -= Responded;
            page.RequestFailed -= Finished;
        }
    }

    // 每個樣本使用全新的瀏覽環境，包含下載靜態檔案與啟動程式的時間。
    Task MobileFirst(IBrowser browser)
    {
        var groups = data.Summary(0);
        int[] rows = [.. new[] { "dueInPeriod", "inProgress", "waiting" }.SelectMany(g => groups.GetValueOrDefault(g) ?? [])];
        var expected = RequestsFor(rows, 0);
        return Measure("mobile-first", "phone", expected, async _ =>
        {
            var page = await OpenPhone(browser);
            try
            {
                return await Load(page, rows, expected, () => page.GotoAsync(app.PageUrl, new() { WaitUntil = WaitUntilState.Commit }));
            }
            finally
            {
                await page.Context.CloseAsync();
            }
        });
    }

    // 逐頁展開後，以切回前景觸發更新，與使用者從其他 App 切回來相同。
    async Task MobileRefresh(IBrowser browser)
    {
        var open = data.Listed(t => t.Status is not (TodoStatus.Done or TodoStatus.Cancelled));
        var pages = Math.Min(MaxPages, (open.Length + 49) / 50);
        var page = await OpenPhone(browser);
        try
        {
            for (var shown = 1; shown <= pages; shown++)
            {
                int[] visible = [.. open.Take(shown * 50)];
                var count = RequestsFor(visible, shown);
                await Reserve("phone", count);
                await Load(page, visible, count, shown == 1 ? () => page.GotoAsync($"{app.PageUrl}#search") : () => page.Locator("#list .more").ClickAsync());
                _throttles["phone"].Sent(count, Stopwatch.GetElapsedTime(_started));
            }
            int[] rows = [.. open.Take(pages * 50)];
            var expected = RequestsFor(rows, pages);
            await Measure("mobile-refresh", "phone", expected, async _ =>
            {
                // 更新前後內容相同，先標記舊的清單，才能分辨是否已經重畫
                await page.EvaluateAsync("document.querySelector('#list').firstElementChild.dataset.stale = ''");
                return await Load(page, rows, expected, () => page.EvaluateAsync("document.dispatchEvent(new Event('visibilitychange'))"));
            });
        }
        finally
        {
            await page.Context.CloseAsync();
        }
    }

    // 各樣本修改不同的待辦，預期版本取自清單。
    Task Write(List<(int Id, int Version, object Body, string Response)> writes)
    {
        var targets = data.Tasks.Where(t => t.Status == TodoStatus.Todo).ToArray();
        return Check("write", () => Measure("write", "api", 1, async index =>
        {
            var task = targets[index];
            var body = new { requestId = TestApp.NewId(), expectedVersion = task.Version, patch = new { notes = WrittenNotes } };
            var (sample, response) = await Send(HttpMethod.Patch, $"/api/tasks/{task.Id}", body);
            Same("寫入後的版本", task.Version + 1, (int)JsonNode.Parse(response)!["task"]!["version"]!);
            writes.Add((task.Id, task.Version + 1, body, response));
            return sample;
        }));
    }

    // 每筆只重送一次，回應須與第一次完全相同。
    Task Replay(List<(int Id, int Version, object Body, string Response)> writes) => Check("replay", () => Measure("replay", "api", 1, async index =>
    {
        if (index >= writes.Count)
            throw new GrowthMismatch("沒有可重送的寫入");
        var (id, _, body, first) = writes[index];
        var (sample, response) = await Send(HttpMethod.Patch, $"/api/tasks/{id}", body);
        return response == first ? sample : throw new GrowthMismatch("重送的回應與第一次不同");
    }));

    // 核對各表筆數。新增的寫入只會多出歷程與請求紀錄。
    void CheckRows(int writes)
    {
        foreach (var (table, count) in data.Rows)
            Same($"{table} 筆數", count + (table is "TaskEvents" or "RequestRecords" ? writes : 0), app.Sql<int>($"SELECT COUNT(*) FROM {table}"));
    }

    // 直接讀資料庫，確認重送沒有多寫，也沒有送出任何通知。
    void CheckWrites(List<(int Id, int Version, object Body, string Response)> writes)
    {
        CheckRows(writes.Count);
        foreach (var (id, version, _, _) in writes)
        {
            Same("重送後的版本", version, app.Sql<int>($"SELECT Version FROM Tasks WHERE Id = {id}"));
            Same("寫入的備註", 1, app.Sql<int>($"SELECT COUNT(*) FROM Tasks WHERE Id = {id} AND Notes = '{WrittenNotes}'"));
            Same("重送後的歷程", version, app.Sql<int>($"SELECT COUNT(*) FROM TaskEvents WHERE TaskId = {id}"));
        }
        Same("送出的通知", 0, app.Ntfy.Requests.Count);
    }
}
