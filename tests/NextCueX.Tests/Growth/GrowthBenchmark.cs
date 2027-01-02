namespace NextCueX.Tests;

/// <summary>只在 scripts/benchmark-growth.sh 指定的階段執行，一般測試一律略過。</summary>
public sealed class GrowthFactAttribute : FactAttribute
{
    // 建立案例時即決定是否略過，略過的案例仍會列在測試結果。
    public GrowthFactAttribute(string stage)
    {
        if (Environment.GetEnvironmentVariable("NEXTCUEX_GROWTH_STAGE") != stage)
            Skip = "完整負載由 scripts/benchmark-growth.sh 執行";
    }
}

/// <summary>容量評估的兩個階段，參數由腳本以環境變數提供。每組規模各用一個程序，記憶體才不會互相影響。</summary>
public sealed class GrowthBenchmark
{
    // 讀取腳本提供的參數。
    static string Option(string name) => Environment.GetEnvironmentVariable($"NEXTCUEX_GROWTH_{name}")!;

    /// <summary>量測一組規模，結果留在暫存目錄。先啟動瀏覽器，缺少時不必等到建置完資料才失敗。</summary>
    [GrowthFact("measure")]
    public async Task 量測()
    {
        var (size, seed) = (GrowthSize.All.Single(s => s.Name == Option("SIZE")), int.Parse(Option("SEED")));
        var chromium = new Chromium();
        await chromium.InitializeAsync();
        try
        {
            using var app = TestApp.ForBenchmark();
            await app.BackedUp();
            var group = await GrowthMeasure.RunAsync(app, size, seed, chromium.Browser);
            GrowthReport.WritePart(Option("WORK"), new(GrowthMeasure.Conditions(seed, chromium.Browser.Version), group));
            Assert.Empty(group.Failures);
        }
        finally
        {
            await chromium.DisposeAsync();
        }
    }

    /// <summary>檢核各組結果後寫出報告。不完整時仍寫出部分結果，但以失敗結束。</summary>
    [GrowthFact("publish")]
    public void 發布()
    {
        var baseline = Option("BASELINE") is { Length: > 0 } path ? GrowthReport.ReadBaseline(path) : null;
        // 量測程序可能在寫出結果後才失敗，例如無法清理，這樣的結果也不算有效
        var broken = Option("BROKEN").Split(' ');
        var parts = GrowthReport.ReadParts(Option("WORK")).Select(p => p.Group.Failures.Count == 0 && broken.Contains(p.Group.Size)
            ? p with { Group = p.Group with { Failures = ["量測程序以失敗結束"] } } : p).ToArray();
        var report = GrowthReport.Build(parts, Option("SIZES").Split(' '), Option("COMMIT"), DateTime.UtcNow, baseline);
        var file = report.Publish(Option("OUTPUT"));
        File.WriteAllText(Path.Combine(Option("WORK"), "summary.txt"), $"{report.Describe()}\n報告：{file}\n");
        Assert.Equal(GrowthReport.Complete, report.Status);
    }
}
