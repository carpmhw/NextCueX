using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace NextCueX.Tests;

/// <summary>決定兩份報告能否直接比較的條件。任何一項不同都不可宣稱改善或退步。</summary>
public sealed record GrowthConditions(
    int DataVersion, int MethodVersion, int Seed, int Warmup, int Samples, string Cpu, int LogicalCores, long MemoryBytes,
    string Os, string Runtime, string GarbageCollector, string Browser)
{
    /// <summary>硬體與執行環境的代號，相同環境得到相同的值，不含主機名稱。</summary>
    public string EnvironmentId => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        Encoding.UTF8.GetBytes(string.Join('|', Cpu, LogicalCores, MemoryBytes, Os, Runtime, GarbageCollector, Browser))))[..12];
}

/// <summary>一項操作的量測。Requests 與 ResponseBytes 為單次操作的中位數，WaitMs 為避開限流的等待合計，不計入延遲。</summary>
public sealed record GrowthOperation(
    string Key, string Scope, double P50Ms, double P95Ms, double MinMs, double MaxMs, double Requests, double ResponseBytes, double WaitMs,
    IReadOnlyList<double> SamplesMs)
{
    /// <summary>相對最小一組的倍數，由發布時填入。</summary>
    public GrowthRatio? RelativeToSmallest { get; init; }
}

/// <summary>倍數。基準為零時不適用，以 null 表示。</summary>
public sealed record GrowthRatio(double? P50, double? P95, double? ResponseBytes);

public sealed record GrowthGroup(
    string Size, IReadOnlyDictionary<string, int> Rows, string Fingerprint, double SeedMs, long SeedPeakBytes, long PeakWorkingSetBytes,
    long SeededDatabaseBytes, long DatabaseBytes, long WalBytes, IReadOnlyDictionary<string, long> TableBytes, IReadOnlyList<double> LoadAverage,
    IReadOnlyList<GrowthOperation> Operations, IReadOnlyList<string> Failures);

/// <summary>單一程序的量測結果，發布時再合併。</summary>
public sealed record GrowthPart(GrowthConditions Conditions, GrowthGroup Group);

public sealed record GrowthDifference(string Group, string Operation, string Metric, double Baseline, double Current, double Change, double? Ratio, bool? OutsideBaselineRange);

/// <summary>與基準的比較。Comparable 為 false 時只列出條件差異，不列出數值；為 true 時，Differences 只會列出基準缺少的規模。</summary>
public sealed record GrowthComparison(string BaselineCommit, bool Comparable, IReadOnlyList<string> Differences, IReadOnlyList<GrowthDifference> Items);

public sealed record GrowthReport(
    string Kind, int FormatVersion, string Status, string Commit, DateTime CreatedAtUtc, GrowthConditions? Conditions,
    IReadOnlyDictionary<string, string> Units, IReadOnlyList<GrowthGroup> Groups, IReadOnlyList<string> Failures, GrowthComparison? Comparison)
{
    public const string KindName = "nextcuex-growth";

    /// <summary>報告欄位改變時遞增，並同步修改 scripts/benchmark-growth.sh 的檢查。</summary>
    public const int CurrentFormat = 1;

    public const string Complete = "complete";

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static readonly Dictionary<string, string> UnitNames = new()
    {
        ["*Ms"] = "毫秒", ["*Bytes"] = "位元組", ["p50Ms、p95Ms"] = "排序後最近秩的第 50、95 百分位",
        ["requests、responseBytes"] = "單次操作的 API 請求數與回應本文，取中位數，不含靜態檔案",
        ["waitMs"] = "為避開限流而等待的合計，不計入延遲",
        ["peakWorkingSetBytes"] = "建置資料後，量測期間整個測試程序的峰值，包含測試框架與核對用的預期清單，不含瀏覽器",
        ["seedPeakBytes"] = "建置資料期間的峰值", ["tableBytes"] = "各表寫入時增加的容量，含索引",
        ["loadAverage"] = "量測開始與結束時，主機最近一分鐘的平均負載",
        ["ratio、relativeToSmallest"] = "倍數，分母為零時為 null，代表不適用",
    };

    /// <summary>最近秩百分位：排序後取第 ceil(p × n) 個，不內插。</summary>
    public static double Percentile(IEnumerable<double> values, double percent)
    {
        var sorted = values.Order().ToArray();
        return sorted[(int)Math.Ceiling(percent / 100 * sorted.Length) - 1];
    }

    /// <summary>倍數，分母為零時不適用。</summary>
    public static double? Ratio(double value, double by) => by == 0 ? null : Math.Round(value / by, 3);

    /// <summary>合併各組並檢核完整性。缺少規模、操作或樣本，或有任何不符時，狀態為 incomplete。</summary>
    public static GrowthReport Build(IReadOnlyList<GrowthPart> parts, IReadOnlyList<string> sizes, string commit, DateTime now, GrowthReport? baseline)
    {
        var failures = new List<string>();
        foreach (var size in sizes)
        {
            if (parts.SingleOrDefault(p => p.Group.Size == size) is not { } part)
            {
                failures.Add($"{size}：沒有結果，量測中斷");
                continue;
            }
            failures.AddRange(part.Group.Failures.Select(f => $"{size}：{f}"));
            foreach (var key in GrowthMeasure.Scopes.Keys)
            {
                var count = part.Group.Operations.SingleOrDefault(o => o.Key == key)?.SamplesMs.Count ?? 0;
                if (count != part.Conditions.Samples)
                    failures.Add($"{size}：{key} 只有 {count} 個樣本，應為 {part.Conditions.Samples} 個");
            }
        }
        if (parts.Select(p => p.Conditions).Distinct().Count() > 1)
            failures.Add("各組的量測條件不一致");

        var smallest = parts.FirstOrDefault(p => p.Group.Size == GrowthSize.All[0].Name)?.Group.Operations.ToDictionary(o => o.Key) ?? [];
        var groups = parts.Select(p => p.Group with
        {
            Operations = [.. p.Group.Operations.Select(o => p.Group.Size != GrowthSize.All[0].Name && smallest.TryGetValue(o.Key, out var first)
                ? o with { RelativeToSmallest = new(Ratio(o.P50Ms, first.P50Ms), Ratio(o.P95Ms, first.P95Ms), Ratio(o.ResponseBytes, first.ResponseBytes)) } : o)],
        }).ToArray();
        var conditions = parts.FirstOrDefault()?.Conditions;
        var complete = failures.Count == 0;
        return new(KindName, CurrentFormat, complete ? Complete : "incomplete", commit, now, conditions, UnitNames, groups, failures,
            complete && baseline is not null ? Compare(baseline, conditions!, groups) : null);
    }

    // 與基準逐項比較。條件或資料不同時只列出差異，不列出數值，避免被誤讀成改善或退步。
    static GrowthComparison Compare(GrowthReport baseline, GrowthConditions conditions, GrowthGroup[] groups)
    {
        var differences = typeof(GrowthConditions).GetProperties()
            .Select(p => (p.Name, Old: $"{p.GetValue(baseline.Conditions)}", New: $"{p.GetValue(conditions)}"))
            .Where(p => p.Old != p.New).Select(p => $"{JsonNamingPolicy.CamelCase.ConvertName(p.Name)}：{p.Old} → {p.New}").ToList();
        var pairs = groups.Join(baseline.Groups, g => g.Size, g => g.Size, (current, old) => (Current: current, Old: old)).ToArray();
        differences.AddRange(pairs.Where(p => p.Current.Fingerprint != p.Old.Fingerprint).Select(p => $"{p.Current.Size}：資料內容不同"));
        if (pairs.Length == 0)
            differences.Add("沒有相同的資料規模");
        if (differences.Count > 0)
            return new(baseline.Commit, false, differences, []);
        differences.AddRange(groups.Where(g => baseline.Groups.All(b => b.Size != g.Size)).Select(g => $"{g.Size}：基準沒有這組規模，未比較"));

        var items = new List<GrowthDifference>();
        foreach (var (current, old) in pairs)
        {
            void Add(string operation, string metric, double before, double after, bool? outside = null) =>
                items.Add(new(current.Size, operation, metric, before, after, Math.Round(after - before, 3), Ratio(after, before), outside));
            foreach (var (now, before) in current.Operations.Join(old.Operations, o => o.Key, o => o.Key, (a, b) => (a, b)))
            {
                Add(now.Key, "p50Ms", before.P50Ms, now.P50Ms, now.P50Ms > before.P95Ms || now.P50Ms < before.MinMs);
                Add(now.Key, "p95Ms", before.P95Ms, now.P95Ms);
                Add(now.Key, "minMs", before.MinMs, now.MinMs);
                Add(now.Key, "requests", before.Requests, now.Requests);
                Add(now.Key, "responseBytes", before.ResponseBytes, now.ResponseBytes);
            }
            Add("", "peakWorkingSetBytes", old.PeakWorkingSetBytes, current.PeakWorkingSetBytes);
            Add("", "databaseBytes", old.DatabaseBytes, current.DatabaseBytes);
            Add("", "walBytes", old.WalBytes, current.WalBytes);
        }
        return new(baseline.Commit, true, differences, items);
    }

    /// <summary>讀取可作為基準的報告。格式不同或不完整的一律拒絕。</summary>
    public static GrowthReport ReadBaseline(string path)
    {
        var report = JsonSerializer.Deserialize<GrowthReport>(File.ReadAllText(path), Json)!;
        return report is { Kind: KindName, FormatVersion: CurrentFormat, Status: Complete }
            ? report : throw new InvalidDataException("基準報告不完整，或格式不同。");
    }

    /// <summary>寫出報告並回傳路徑。一律使用新檔名，不完整的另外標示，既有的基準不會被覆蓋。</summary>
    public string Publish(string directory)
    {
        Directory.CreateDirectory(directory);
        var name = $"growth-{CreatedAtUtc:yyyyMMdd'T'HHmmss'Z'}-{Commit[..Math.Min(7, Commit.Length)]}{(Status == Complete ? "" : "-incomplete")}.json";
        var path = Path.Combine(directory, name);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, Json));
        File.Move(path + ".tmp", path, overwrite: false);
        return path;
    }

    /// <summary>單一程序的結果，供發布時讀取。</summary>
    public static void WritePart(string directory, GrowthPart part) =>
        File.WriteAllText(Path.Combine(directory, $"{part.Group.Size}.part.json"), JsonSerializer.Serialize(part, Json));

    /// <summary>讀取已完成的各組，依規模排列。中斷的組別沒有檔案，由檢核指出。</summary>
    public static GrowthPart[] ReadParts(string directory) =>
        [.. GrowthSize.All.Select(s => Path.Combine(directory, $"{s.Name}.part.json")).Where(File.Exists)
            .Select(path => JsonSerializer.Deserialize<GrowthPart>(File.ReadAllText(path), Json)!)];

    /// <summary>供終端機閱讀的摘要。</summary>
    public string Describe()
    {
        static string MiB(double bytes) => $"{bytes / 1024 / 1024:0.00} MiB";
        var text = new StringBuilder($"狀態：{(Status == Complete ? "完整" : "不完整，不可作為基準")}\n");
        foreach (var failure in Failures)
            text.AppendLine($"  ✗ {failure}");
        foreach (var group in Groups)
        {
            text.AppendLine($"\n{group.Size}：{string.Join("、", group.Rows.Select(r => $"{r.Key} {r.Value:N0}"))}");
            text.AppendLine($"  資料庫 {MiB(group.DatabaseBytes)}，WAL {MiB(group.WalBytes)}，量測峰值 {MiB(group.PeakWorkingSetBytes)}，建置 {group.SeedMs / 1000:0.0} 秒，主機負載 {string.Join(" → ", group.LoadAverage)}");
            text.AppendLine($"  {"操作",-20}{"最小 ms",9}{"p50 ms",10}{"p95 ms",10}{"請求",6}{"回應",14}{"對最小組",10}");
            foreach (var o in group.Operations)
                text.AppendLine($"  {o.Key,-22}{o.MinMs,10:0.0}{o.P50Ms,10:0.0}{o.P95Ms,10:0.0}{o.Requests,8:0}{MiB(o.ResponseBytes),16}{(o.RelativeToSmallest?.P50 is { } ratio ? $"{ratio:0.0}x" : "—"),12}");
        }
        if (Comparison is { Comparable: false })
            text.AppendLine($"\n與基準 {Comparison.BaselineCommit} 不可直接比較：\n  {string.Join("\n  ", Comparison.Differences)}");
        else if (Comparison is not null)
        {
            text.AppendLine($"\n與基準 {Comparison.BaselineCommit} 比較，只列出 p50 超出基準範圍（最小值至 p95）的項目。單次結果不足以認定退步，請同機重跑三輪：");
            var outside = Comparison.Items.Where(i => i.OutsideBaselineRange == true).ToArray();
            foreach (var i in outside)
                text.AppendLine($"  {i.Group} {i.Operation}：{i.Baseline:0.0} → {i.Current:0.0} ms（{i.Change:+0.0;-0.0} ms，{(i.Ratio is { } ratio ? $"{ratio:0.00}x" : "倍數不適用")}）");
            if (outside.Length == 0)
                text.AppendLine("  沒有");
            // 請求數與回應大小沒有雜訊，有變動就代表行為改變
            foreach (var i in Comparison.Items.Where(i => i.Metric is "requests" or "responseBytes" && i.Change != 0))
                text.AppendLine($"  {i.Group} {i.Operation} 的{(i.Metric == "requests" ? "請求數" : "回應位元組")}：{i.Baseline:0} → {i.Current:0}");
            foreach (var difference in Comparison.Differences)
                text.AppendLine($"  {difference}");
        }
        return text.ToString();
    }
}
