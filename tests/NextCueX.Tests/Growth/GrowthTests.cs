using System.Diagnostics;
using System.Text.Json;
using NextCueX.Core;

namespace NextCueX.Tests;

/// <summary>以縮小的資料驗證容量評估工具本身，不執行完整負載，也不核對耗時。</summary>
public sealed class GrowthTests(Chromium chromium) : IClassFixture<Chromium>
{
    const int Seed = 7;
    static readonly GrowthSize Sample = new("small", 200, 2_000, 500);

    /// <summary>儲存庫根目錄。</summary>
    static string Root
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(directory!.FullName, "NextCueX.slnx")))
                directory = directory.Parent;
            return directory.FullName;
        }
    }

    /// <summary>啟動服務並寫入縮小的資料，break 可在量測前改壞資料庫。</summary>
    async Task<GrowthGroup> Run(string? breakSql = null, int samples = 2, int limit = 120)
    {
        using var app = TestApp.ForBenchmark();
        await app.BackedUp();
        var data = GrowthData.Seed(app.DatabasePath, Sample, Seed, app.Clock.Now);
        if (breakSql is not null)
            app.Execute(breakSql);
        // 資料改壞時畫面不會符合預期，不必等到正式量測的上限
        return await new GrowthMeasure(app, data, warmup: 1, samples, limit, breakSql is null ? 30_000 : 3_000).RunAsync(chromium.Browser);
    }

    /// <summary>只寫入資料，不量測。由呼叫端釋放服務。</summary>
    static async Task<(GrowthData Data, TestApp App)> Seeded(GrowthSize size, int seed = Seed)
    {
        var app = TestApp.ForBenchmark();
        await app.BackedUp();
        return (GrowthData.Seed(app.DatabasePath, size, seed, app.Clock.Now), app);
    }

    [Theory]
    [InlineData("--database", "/data/nextcuex.db")]
    [InlineData("--url", "http://127.0.0.1:5180")]
    [InlineData("--token", "secret")]
    [InlineData("--size", "huge")]
    [InlineData("--seed", "abc")]
    [InlineData("--seed", "-1")]
    [InlineData("--baseline", "http://127.0.0.1:5180/report.json")]
    [InlineData("--baseline", "/data/nextcuex.db")]
    [InlineData("--baseline", "")]
    [InlineData("--size", null)]
    public async Task 命令拒絕既有資料庫_網址_憑證與無效參數(string option, string? value)
    {
        var (code, output) = await Script(value is null ? [option] : [option, value]);
        Assert.Equal(2, code);
        Assert.Contains("用法", output);
        Assert.DoesNotContain("建置", output);
    }

    [Theory]
    [InlineData("""{"kind":"other","formatVersion":1,"status":"complete"}""")]
    [InlineData("""{"kind":"nextcuex-growth","formatVersion":2,"status":"complete"}""")]
    [InlineData("""{"kind":"nextcuex-growth","formatVersion":1,"status":"incomplete"}""")]
    [InlineData("not json")]
    public async Task 命令拒絕不完整或格式不同的基準(string content)
    {
        var file = Path.Combine(Path.GetTempPath(), $"nextcuex-test-{TestApp.NewId()}.json");
        await File.WriteAllTextAsync(file, content);
        try
        {
            Assert.Equal(2, (await Script(["--baseline", file])).Code);
            Assert.ThrowsAny<Exception>(() => GrowthReport.ReadBaseline(file));
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>執行腳本並取得結束碼與輸出。參數無效時應在建置前結束。</summary>
    static async Task<(int Code, string Output)> Script(string[] args)
    {
        var start = new ProcessStartInfo("bash", [Path.Combine(Root, "scripts", "benchmark-growth.sh"), .. args]) { RedirectStandardError = true, RedirectStandardOutput = true };
        using var process = Process.Start(start)!;
        var (output, error) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            // 參數檢查失效時會開始完整負載，必須停止，不可留在背景執行
            process.Kill(entireProcessTree: true);
            throw;
        }
        return (process.ExitCode, await output + await error);
    }

    [Theory]
    [InlineData("measure")]
    [InlineData("publish")]
    public void 一般測試略過完整負載(string stage) => Assert.NotNull(new GrowthFactAttribute(stage).Skip);

    [Fact]
    public async Task 相同種子重跑得到相同資料_不同種子則不同()
    {
        var (first, app1) = await Seeded(Sample);
        var (second, app2) = await Seeded(Sample);
        var (other, app3) = await Seeded(Sample, Seed + 1);
        using (app1) using (app2) using (app3)
        {
            Assert.Equal(first.Fingerprint, second.Fingerprint);
            Assert.Equal(first.Rows, second.Rows);
            Assert.NotEqual(first.Fingerprint, other.Fingerprint);
            const string content = "SELECT group_concat(Id || Title || Status || ifnull(DueOrderUtc, '') || Version) FROM Tasks";
            Assert.Equal(app1.Sql<string>(content), app2.Sql<string>(content));
        }
    }

    [Fact]
    public async Task 歷程增加十倍時_待辦的狀態_期限與關鍵字不變()
    {
        var (few, app1) = await Seeded(Sample with { Events = Sample.Tasks });
        var (many, app2) = await Seeded(Sample);
        using (app1) using (app2)
        {
            static object[] Shape(GrowthData data) => [.. data.Tasks.Select(t => (object)(t.Id, t.Title, t.Notes, t.Project, t.Status, t.Priority, t.DueDate, t.DueAtUtc, t.ReviewDate, t.RemindHint))];
            Assert.Equal(Shape(few), Shape(many));
            Assert.Equal(Sample.Tasks, app1.Sql<int>("SELECT COUNT(*) FROM TaskEvents"));
        }
    }

    [Fact]
    public async Task 假資料的筆數_版本_關聯與唯一鍵都符合正式規則()
    {
        var (data, app) = await Seeded(Sample);
        using (app)
        {
            Assert.Equal(200, app.Sql<int>("SELECT COUNT(*) FROM Tasks"));
            Assert.Equal(2_000, app.Sql<int>("SELECT COUNT(*) FROM TaskEvents"));
            Assert.Equal(500, app.Sql<int>("SELECT COUNT(*) FROM Deliveries"));
            Assert.Equal(500, app.Sql<int>("SELECT COUNT(DISTINCT Key) FROM Deliveries"));
            foreach (var (table, count) in data.Rows)
                Assert.Equal(count, app.Sql<int>($"SELECT COUNT(*) FROM {table}"));
            // 每次寫入各留一筆重送紀錄，與正式行為相同
            Assert.Equal(data.Rows["TaskEvents"] + data.Rows["Reminders"], data.Rows["RequestRecords"]);
            Assert.Equal("ok", app.Sql<string>("PRAGMA integrity_check"));
            Assert.Equal("", app.Sql<string>("SELECT * FROM pragma_foreign_key_check"));
            // 版本連續，且與待辦目前的版本相同
            Assert.Equal(0, app.Sql<int>("""
                SELECT COUNT(*) FROM Tasks t WHERE t.Version <> (SELECT COUNT(*) FROM TaskEvents e WHERE e.TaskId = t.Id)
                    OR t.Version <> (SELECT MAX(Version) FROM TaskEvents e WHERE e.TaskId = t.Id)
                """));
            // 最後一次異動與待辦的更新時間相同，時間依序遞增且不晚於現在
            Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM Tasks t JOIN TaskEvents e ON e.TaskId = t.Id AND e.Version = t.Version WHERE e.OccurredAtUtc <> t.UpdatedAtUtc"));
            Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM TaskEvents a JOIN TaskEvents b ON a.TaskId = b.TaskId AND b.Version = a.Version + 1 WHERE b.OccurredAtUtc < a.OccurredAtUtc"));
            Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM TaskEvents WHERE OccurredAtUtc > '2026-12-22T01:00:00Z'"));
            Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM Deliveries WHERE NextAttemptAtUtc IS NOT NULL"));
            Assert.NotEmpty(data.Found(GrowthData.SymbolKeyword));
            Assert.Contains(data.Tasks, t => t.Title.Contains("1000 元"));
        }
    }

    [Fact]
    public async Task 縮小的資料可完成全部操作並產生完整報告_內容不含資料與憑證()
    {
        var group = await Run();
        Assert.Empty(group.Failures);
        Assert.Equal(GrowthMeasure.Scopes.Keys, group.Operations.Select(o => o.Key));
        Assert.All(group.Operations, o => Assert.Equal(2, o.SamplesMs.Count));
        var operations = group.Operations.ToDictionary(o => o.Key);
        Assert.Equal(1, operations["summary-day"].Requests);
        Assert.Equal(6, operations["mobile-first"].Requests); // 摘要、回顧、逾期、收件匣、異動與一頁提醒
        Assert.Equal(8, operations["mobile-refresh"].Requests); // 另有兩頁搜尋結果
        Assert.True(operations["mobile-first"].ResponseBytes > operations["summary-day"].ResponseBytes);
        Assert.True(group.PeakWorkingSetBytes > 50 << 20 && group.DatabaseBytes > 100 << 10);
        Assert.Equal(group.SeededDatabaseBytes, group.DatabaseBytes, tolerance: 1 << 20);

        var conditions = GrowthMeasure.Conditions(Seed, chromium.Browser.Version, 1, 2);
        var report = GrowthReport.Build([new(conditions, group)], ["small"], "abcdef0123", DateTime.UtcNow, null);
        Assert.Equal(GrowthReport.Complete, report.Status);
        var directory = Directory.CreateTempSubdirectory("nextcuex-test-").FullName;
        try
        {
            var text = await File.ReadAllTextAsync(report.Publish(directory)) + report.Describe();
            foreach (var secret in new[] { "token", "冷氣", "細節", "到時候提醒我", "reminder-1", "量測時寫入", "requestId" })
                Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Environment.MachineName, text, StringComparison.Ordinal);
            // 寫出後可再讀回作為基準，相同條件可以比較
            var baseline = GrowthReport.ReadBaseline(Directory.GetFiles(directory).Single());
            Assert.True(GrowthReport.Build([new(conditions, group)], ["small"], "other", DateTime.UtcNow, baseline).Comparison!.Comparable);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    // 遺漏歷程
    [InlineData("DELETE FROM TaskEvents WHERE Id = 5", "筆數")]
    // 摘要的分組改變
    [InlineData("UPDATE Tasks SET ReviewDate = '2026-12-20' WHERE Id = (SELECT Id FROM Tasks WHERE Status = 'Todo' AND DueOrderUtc IS NULL AND ReviewDate IS NULL LIMIT 1)", "summary-day")]
    // 期限改變使次序與分組不符
    [InlineData("UPDATE Tasks SET DueDate = NULL, DueAtUtc = NULL, DueOrderUtc = NULL WHERE Id = (SELECT Id FROM Tasks WHERE DueOrderUtc IS NOT NULL ORDER BY DueOrderUtc LIMIT 1)", "list-first")]
    [InlineData("UPDATE Tasks SET Status = 'Done' WHERE Id = (SELECT Id FROM Tasks WHERE Status = 'Waiting' AND DueOrderUtc IS NULL LIMIT 1)", "mobile-first")]
    // 請求紀錄沒有留下，重送被當成新的寫入
    [InlineData("CREATE TRIGGER lose AFTER INSERT ON RequestRecords BEGIN DELETE FROM RequestRecords WHERE RequestId = NEW.RequestId; END", "replay")]
    // 一次寫入留下兩筆歷程
    [InlineData("CREATE TRIGGER twice AFTER INSERT ON TaskEvents WHEN NEW.Type = 'Updated' BEGIN INSERT INTO TaskEvents (TaskId, Type, Client, Version, OccurredAtUtc, ChangesJson) VALUES (NEW.TaskId, 'x', 'x', NEW.Version + 100, NEW.OccurredAtUtc, '{}'); END", "寫入核對")]
    public async Task 資料遺漏_重送多寫時指出失敗項且不成為有效基準(string sql, string failed)
    {
        var group = await Run(sql, samples: 1);
        Assert.Contains(group.Failures, f => f.StartsWith(failed));
        var report = GrowthReport.Build([new(GrowthMeasure.Conditions(Seed, "x", 1, 1), group)], ["small"], "abcdef0", DateTime.UtcNow, Report(1));
        Assert.Equal("incomplete", report.Status);
        Assert.Contains(report.Failures, f => f.Contains(failed));
        Assert.Null(report.Comparison);
    }

    [Fact]
    public async Task 遇到限流時整組作廢並停止後續操作()
    {
        var group = await Run(samples: 30, limit: 10_000);
        Assert.Contains("429", Assert.Single(group.Failures));
        Assert.DoesNotContain(group.Operations, o => o.Key is "write" or "mobile-first");
    }

    [Fact]
    public async Task 手機頁遇到限流時指出原因_不記成逾時()
    {
        using var app = TestApp.ForBenchmark();
        await app.BackedUp();
        var data = GrowthData.Seed(app.DatabasePath, Sample, Seed, app.Clock.Now);
        using var phone = app.As(TestApp.Phone);
        for (var i = 0; i < 118; i++)
            await app.Send(HttpMethod.Get, "/api/changes", http: phone);
        var group = await new GrowthMeasure(app, data, warmup: 1, samples: 1).RunAsync(chromium.Browser);
        Assert.Equal("mobile-first：遇到限流（429），整組結果無效", Assert.Single(group.Failures));
        Assert.DoesNotContain(group.Operations, o => o.Key == "write");
    }

    [Fact]
    public void 節流讓任何一分鐘都不超過額度_並預留整次操作的請求量()
    {
        var throttle = new GrowthThrottle(limit: 10);
        Assert.Equal(TimeSpan.Zero, throttle.WaitFor(8, TimeSpan.Zero));
        throttle.Sent(6, TimeSpan.Zero);
        throttle.Sent(2, TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.Zero, throttle.WaitFor(2, TimeSpan.FromSeconds(10)));
        Assert.Equal(TimeSpan.FromSeconds(51), throttle.WaitFor(8, TimeSpan.FromSeconds(10)));
        Assert.Equal(TimeSpan.FromSeconds(56), throttle.WaitFor(9, TimeSpan.FromSeconds(10)));
        Assert.Equal(TimeSpan.Zero, throttle.WaitFor(8, TimeSpan.FromSeconds(61)));
    }

    [Fact]
    public void 百分位採最近秩_倍數在分母為零時不適用()
    {
        var values = Enumerable.Range(1, 30).Select(i => (double)i).Reverse().ToArray();
        Assert.Equal(15, GrowthReport.Percentile(values, 50));
        Assert.Equal(29, GrowthReport.Percentile(values, 95));
        Assert.Equal(4, GrowthReport.Percentile([4], 95));
        Assert.Null(GrowthReport.Ratio(5, 0));
        Assert.Equal(2.5, GrowthReport.Ratio(5, 2));
    }

    static readonly GrowthConditions Fixed = new(1, 1, Seed, 3, 30, "cpu", 8, 1 << 30, "linux", ".NET", "workstation", "Chromium 1");

    /// <summary>固定內容的一組結果，所有延遲都是 1 至 30 的倍數。</summary>
    static GrowthPart Part(string size, double scale, GrowthConditions? conditions = null, string fingerprint = "A") => new(conditions ?? Fixed,
        new(size, new Dictionary<string, int> { ["Tasks"] = 1 }, fingerprint, 1000, 1, 100 << 20, 1, 3 << 20, 1 << 20, new Dictionary<string, long> { ["Tasks"] = 4096 }, [0.5, 1],
            [.. GrowthMeasure.Scopes.Select(s => new GrowthOperation(s.Key, s.Value, 15 * scale, 29 * scale, scale, 30 * scale, 1, 0, 0,
                [.. Enumerable.Range(1, 30).Select(i => i * scale)]))], []));

    static GrowthReport Report(double scale, GrowthReport? baseline = null, GrowthConditions? conditions = null, string fingerprint = "A") =>
        GrowthReport.Build([Part("small", scale, conditions, fingerprint)], ["small"], "abcdef0123", DateTime.UtcNow, baseline);

    [Fact]
    public void 較大的組別列出相對小組的倍數與單位()
    {
        var report = GrowthReport.Build([Part("small", 1), Part("medium", 4)], ["small", "medium"], "abcdef0123", DateTime.UtcNow, null);
        Assert.Equal(GrowthReport.Complete, report.Status);
        Assert.All(report.Groups[0].Operations, o => Assert.Null(o.RelativeToSmallest));
        Assert.All(report.Groups[1].Operations, o => Assert.Equal(new GrowthRatio(4, 4, null), o.RelativeToSmallest)); // 回應大小為零，不適用
        var text = report.Describe();
        Assert.Contains("資料庫 3.00 MiB，WAL 1.00 MiB，量測峰值 100.00 MiB，建置 1.0 秒，主機負載 0.5 → 1", text);
        Assert.Equal("毫秒", report.Units["*Ms"]);
        Assert.Equal("位元組", report.Units["*Bytes"]);
    }

    [Fact]
    public void 缺少組別_操作或樣本時標記為不完整並指出項目()
    {
        var part = Part("small", 1);
        var operations = part.Group.Operations.Where(o => o.Key != "replay").Select(o => o.Key == "write" ? o with { SamplesMs = [1, 2] } : o).ToArray();
        var report = GrowthReport.Build([part with { Group = part.Group with { Operations = operations } }], ["small", "large"], "abcdef0123", DateTime.UtcNow, Report(1));
        Assert.Equal("incomplete", report.Status);
        Assert.Null(report.Comparison);
        Assert.Equal(["small：write 只有 2 個樣本，應為 30 個", "small：replay 只有 0 個樣本，應為 30 個", "large：沒有結果，量測中斷"], report.Failures);
        Assert.Contains("不可作為基準", report.Describe());
        Assert.Equal("incomplete", GrowthReport.Build([], ["small"], "abcdef0123", DateTime.UtcNow, null).Status);
    }

    [Fact]
    public void 條件相同時列出絕對值與倍數_並標示超出基準範圍的項目()
    {
        var comparison = Report(3, Report(1)).Comparison!;
        Assert.True(comparison.Comparable);
        var item = comparison.Items.Single(i => i is { Operation: "write", Metric: "p50Ms" });
        Assert.Equal((15, 45, 30, 3, true), (item.Baseline, item.Current, item.Change, item.Ratio, item.OutsideBaselineRange));
        Assert.Null(comparison.Items.First(i => i.Metric == "responseBytes").Ratio);
        Assert.Contains(comparison.Items, i => i.Metric == "peakWorkingSetBytes");
        // 仍在基準的樣本範圍內時不標示
        Assert.DoesNotContain(Report(1.5, Report(1)).Comparison!.Items, i => i.OutsideBaselineRange == true);
    }

    [Fact]
    public void 請求數或回應大小有變動_或基準缺少規模時_在摘要列出()
    {
        var part = Part("small", 1);
        var changed = part with { Group = part.Group with { Operations = [.. part.Group.Operations.Select(o => o.Key == "mobile-refresh" ? o with { Requests = 4, ResponseBytes = 90 } : o)] } };
        var report = GrowthReport.Build([changed, Part("medium", 1)], ["small", "medium"], "abcdef0123", DateTime.UtcNow, Report(1));
        Assert.True(report.Comparison!.Comparable);
        var text = report.Describe();
        Assert.Contains("small mobile-refresh 的請求數：1 → 4", text);
        Assert.Contains("small mobile-refresh 的回應位元組：0 → 90", text);
        Assert.Contains("medium：基準沒有這組規模", text);
    }

    [Fact]
    public void 環境_種子_方法或資料不同時只列差異_不比較數值()
    {
        foreach (var (conditions, fingerprint, expected) in new[]
        {
            (Fixed with { Cpu = "other" }, "A", "cpu：cpu → other"), (Fixed with { Seed = 8 }, "A", "seed：7 → 8"),
            (Fixed with { MethodVersion = 2 }, "A", "methodVersion：1 → 2"), (Fixed, "B", "small：資料內容不同"),
        })
        {
            var report = Report(3, Report(1), conditions, fingerprint);
            Assert.Equal(GrowthReport.Complete, report.Status);
            Assert.False(report.Comparison!.Comparable);
            Assert.Contains(expected, report.Comparison.Differences);
            Assert.Empty(report.Comparison.Items);
            Assert.Contains("不可直接比較", report.Describe());
        }
    }

    [Fact]
    public void 發布時使用新檔名_不完整的另外標示且不覆蓋既有報告()
    {
        var directory = Directory.CreateTempSubdirectory("nextcuex-test-").FullName;
        try
        {
            var report = Report(1);
            var path = report.Publish(directory);
            Assert.ThrowsAny<IOException>(() => (report with { Failures = ["x"] }).Publish(directory));
            Assert.Equal(GrowthReport.Complete, GrowthReport.ReadBaseline(path).Status);
            var failed = (report with { Status = "incomplete" }).Publish(directory);
            Assert.EndsWith("-incomplete.json", failed);
            Assert.Throws<InvalidDataException>(() => GrowthReport.ReadBaseline(failed));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
