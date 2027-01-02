using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NextCueX.Core;
using NextCueX.Infrastructure;

namespace NextCueX.Tests;

/// <summary>一組資料規模。歷程筆數須為待辦的 1 倍或 10 倍，才能依固定比例分配。</summary>
public sealed record GrowthSize(string Name, int Tasks, int Events, int Deliveries)
{
    public static readonly GrowthSize[] All = [new("small", 1_000, 1_000, 1_000), new("medium", 10_000, 10_000, 10_000), new("large", 10_000, 100_000, 100_000)];
}

/// <summary>
/// 以固定種子產生並寫入的假資料。預期結果由這份清單推算，不使用受測的查詢，才能發現查詢本身的錯誤。
/// 待辦的屬性使用獨立的亂數序列，因此中、大兩組的狀態、期限與關鍵字完全相同，差別只在歷程與投遞。
/// </summary>
public sealed class GrowthData
{
    /// <summary>分布或內容有任何改變時遞增，舊報告才不會被拿來直接比較。</summary>
    public const int Version = 1;

    public const string ChineseKeyword = "維修";
    public const string SymbolKeyword = "100%";
    public const string MissingKeyword = "查無此項";

    const int BatchSize = 500;
    static readonly TimeSpan Taipei = TimeSpan.FromHours(8);
    static readonly string[] Clients = ["chatgpt", "claude", "phone"];
    static readonly string[] Projects = ["家務", "工作", "採買", "健康", "旅行", "車輛", "學習", "理財"];
    static readonly string[] Subjects = ["冷氣", "水電", "保單", "報表", "機票", "牙醫", "輪胎", "書單", "合約", "相片"];
    static readonly string[] Actions = ["確認", "整理", "聯絡", "預約", "更新", "比較", "繳費", "歸還"];
    static readonly DateTime Start = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    readonly DateTime _now;
    readonly DateOnly _today;
    readonly Random _history;
    readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    readonly List<Reminder> _reminders = [];
    readonly HashSet<int> _hints = [];

    public GrowthSize Size { get; }

    /// <summary>寫入後的待辦，編號由 1 連續遞增。版本等於歷程筆數。</summary>
    public List<TodoTask> Tasks { get; } = [];

    /// <summary>各表預期的筆數。</summary>
    public SortedDictionary<string, int> Rows { get; } = new(StringComparer.Ordinal);

    /// <summary>各表寫入時資料庫增加的容量，含索引。</summary>
    public SortedDictionary<string, long> TableBytes { get; } = new(StringComparer.Ordinal);

    /// <summary>全部內容的雜湊。相同代表兩次量測使用完全相同的資料。</summary>
    public string Fingerprint { get; private set; } = "";

    // 歷程與投遞使用另一組亂數，筆數不同時才不會改變待辦的屬性。
    GrowthData(GrowthSize size, int seed, DateTimeOffset now)
    {
        (Size, _now, _today, _history) = (size, now.UtcDateTime, DateOnly.FromDateTime(now.ToOffset(Taipei).DateTime), new Random(seed ^ 0x2F6E2B1));
    }

    /// <summary>產生資料並寫入已套用遷移的空資料庫。</summary>
    public static GrowthData Seed(string database, GrowthSize size, int seed, DateTimeOffset now)
    {
        var data = new GrowthData(size, seed, now);
        data.SeedTasks(database, seed);
        data.SeedReminders(database);
        data.Fingerprint = Convert.ToHexString(data._hash.GetHashAndReset());
        return data;
    }

    // 待辦、歷程與各次寫入的重送紀錄。每批一起寫入，檔案內的排列才接近長期累積的結果。
    void SeedTasks(string database, int seed)
    {
        var random = new Random(seed);
        var byStatus = Shuffle(random, Size.Tasks);
        var byContent = Shuffle(random, Size.Tasks);
        var extra = Size.Events / Size.Tasks - 1;
        foreach (var batch in Enumerable.Range(0, Size.Tasks).Chunk(BatchSize))
        {
            var (tasks, events, requests) = (new List<TodoTask>(), new List<TaskEvent>(), new List<RequestRecord>());
            foreach (var index in batch)
            {
                // 十筆中有一筆經常修改，占去一半的額外歷程
                var versions = 1 + (index % 10 == 0 ? extra * 5 : extra * 5 / 9);
                tasks.Add(Build(index + 1, versions, random, byStatus[index] * 100 / Size.Tasks, byContent[index], events, requests));
            }
            Save(database, tasks);
            Save(database, events);
            Save(database, requests);
            Tasks.AddRange(tasks);
        }
    }

    // 決定一筆待辦的最終內容，再依序重現每次異動，歷程與請求紀錄因此與正式寫入的格式相同。
    TodoTask Build(int id, int versions, Random random, int percent, int content, List<TaskEvent> events, List<RequestRecord> requests)
    {
        var status = percent switch
        {
            < 60 => TodoStatus.Done, < 65 => TodoStatus.Cancelled, < 70 => TodoStatus.Inbox, < 85 => TodoStatus.Todo,
            < 88 => TodoStatus.InProgress, < 92 => TodoStatus.Waiting, _ => TodoStatus.Someday,
        };
        var subject = Subjects[random.Next(Subjects.Length)];
        // 「1000 元」用來確認百分比符號只比對字面，沒有被當成萬用字元
        var mark = (content % 20 == 0 ? ChineseKeyword : "") + (content % 100) switch { 1 => $" 完成 {SymbolKeyword}", 2 => " 預算 1000 元", _ => "" };
        var notes = $"{subject}的細節：先看上次的紀錄，再決定要不要改時間。編號 {id}。";
        var (dated, exact, offset, minute) = (random.Next(2) == 0, random.Next(2) == 0, random.Next(-30, 61), random.Next(9 * 60, 21 * 60));
        var (review, reviewOffset) = (random.Next(5) == 0, random.Next(-10, 31));
        var task = new TodoTask
        {
            Title = $"{Actions[random.Next(Actions.Length)]}{subject}{mark}",
            Notes = versions > 2 ? $"{notes}（草稿）" : notes,
            Project = random.Next(4) == 0 ? null : Projects[random.Next(Projects.Length)],
            Priority = random.Next(10) switch { 0 => TodoPriority.High, < 3 => TodoPriority.Low, _ => TodoPriority.Normal },
            ReviewDate = !dated && review ? _today.AddDays(reviewOffset) : null,
            CreatedAtUtc = Start.AddMinutes(random.Next((int)(_now.AddDays(-2) - Start).TotalMinutes)),
        };
        SetId(task, id);
        if (content % 25 == 3 && status is not (TodoStatus.Done or TodoStatus.Cancelled))
        {
            _hints.Add(id);
            task.RemindHint = "到時候提醒我";
            task.RemindHintRecordedOn = LocalTime.DateIn(task.CreatedAtUtc, LocalTime.Default);
        }
        // 固定二十筆在一天內異動過，不隨總量增加，與單人使用的情形相同
        var last = content < Math.Min(20, Size.Tasks / 10) ? _now.AddMinutes(-_history.Next(1, 24 * 60))
            : task.CreatedAtUtc.AddMinutes(_history.Next(1, (int)(_now.AddDays(-1) - task.CreatedAtUtc).TotalMinutes));

        var before = new Dictionary<string, string?>();
        for (var version = 1; version <= versions; version++)
        {
            var at = version == versions ? last : task.CreatedAtUtc + (last - task.CreatedAtUtc) * ((version - 1) / (double)versions);
            at = at.AddTicks(-(at.Ticks % TimeSpan.TicksPerSecond));
            var type = "Updated";
            if (version == 1)
            {
                task.SetStatus(versions == 1 ? status : status == TodoStatus.Inbox ? TodoStatus.Todo : TodoStatus.Inbox, at);
                task.SetDue(null, null, LocalTime.Default);
                if (dated && status != TodoStatus.Someday)
                {
                    var day = _today.AddDays(offset);
                    task.SetDue(exact ? null : day, exact ? new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), Taipei).UtcDateTime.AddMinutes(minute) : null, LocalTime.Default);
                }
                // 服務不接受直接新增已結束的事項，只有匯入會產生這樣的歷程
                type = task.IsClosed ? TaskEvent.Imported : "Created";
            }
            else if (version == versions)
            {
                task.SetStatus(status, at);
                type = "StatusChanged";
            }
            else
            {
                task.Notes = version == versions - 1 ? notes : $"{notes}（第 {version} 次）";
            }
            task.Touch(at);

            var client = type == TaskEvent.Imported ? TaskEvent.SystemClient : Clients[_history.Next(Clients.Length)];
            var after = TaskService.Snapshot(task);
            events.Add(new()
            {
                TaskId = id, Type = type, Client = client, Version = version, OccurredAtUtc = at,
                ChangesJson = JsonSerializer.Serialize(after.Where(f => f.Value != before.GetValueOrDefault(f.Key))
                    .ToDictionary(f => f.Key, f => new FieldChange(before.GetValueOrDefault(f.Key), f.Value)), TodoJson.Options),
            });
            before = after;
            var date = LocalTime.DateIn(at, LocalTime.Default);
            if (type != TaskEvent.Imported)
                requests.Add(Request(new WriteResult(TaskView.From(task, at), date, LocalTime.Weekday(date), [], []), at));
        }
        return task;
    }

    // 已送出的提醒與投遞各一筆，另有少量摘要投遞與尚未到時間的提醒。
    void SeedReminders(string database)
    {
        var summaries = Size.Deliveries / 50;
        var sent = Size.Deliveries - summaries;
        var open = Tasks.Where(t => !t.IsClosed && !_hints.Contains(t.Id)).Select(t => t.Id).ToArray();
        var all = Tasks.Where(t => !_hints.Contains(t.Id)).Select(t => t.Id).ToArray();
        _history.Shuffle(open);
        var pending = open.Take(Size.Tasks * 3 / 100).ToArray();
        foreach (var batch in Enumerable.Range(1, sent + pending.Length).Chunk(BatchSize))
        {
            var (reminders, deliveries, attempts, requests) = (new List<Reminder>(), new List<Delivery>(), new List<DeliveryAttempt>(), new List<RequestRecord>());
            foreach (var id in batch)
            {
                var waiting = id > sent;
                var at = waiting ? _now.AddMinutes(_history.Next(60, 60 * 24 * 60)) : Start.AddMinutes(_history.Next((int)(_now.AddDays(-3) - Start).TotalMinutes));
                var created = waiting ? _now.AddDays(-2) : at.AddDays(-1);
                var reminder = new Reminder { TaskId = waiting ? pending[id - sent - 1] : all[_history.Next(all.Length)], CreatedAtUtc = created };
                SetId(reminder, id);
                reminder.Schedule(at, created);
                reminders.Add(reminder);
                var day = LocalTime.DateIn(created, LocalTime.Default);
                requests.Add(Request(new ReminderResult(ReminderView.From(reminder, Tasks[reminder.TaskId - 1].Title, null), day, LocalTime.Weekday(day)), created));
                if (waiting)
                    continue;
                var unknown = id % 50 == 0;
                reminder.Settle(unknown ? ReminderStatus.Unknown : ReminderStatus.Sent);
                Deliver(new() { Key = $"reminder-{id}-v1", Kind = DeliveryKind.Reminder, ReminderId = id, ReminderVersion = 1, ScheduledAtUtc = at }, id, unknown, deliveries, attempts);
            }
            Save(database, reminders);
            Save(database, deliveries);
            Save(database, attempts);
            Save(database, requests);
            _reminders.AddRange(reminders);
        }
        foreach (var batch in Enumerable.Range(0, summaries).Chunk(BatchSize))
        {
            var (deliveries, attempts) = (new List<Delivery>(), new List<DeliveryAttempt>());
            foreach (var index in batch)
            {
                var (kind, day) = (index % 2 == 0 ? DeliveryKind.Daily : DeliveryKind.Evening, _today.AddDays(-1 - index / 2));
                var at = LocalTime.StartOfDayUtc(day, LocalTime.Default).AddHours(kind == DeliveryKind.Daily ? 8 : 21);
                Deliver(new() { Key = SummarySchedule.KeyOf(kind, day), Kind = kind, ScheduledAtUtc = at }, sent + index + 1, false, deliveries, attempts);
            }
            Save(database, deliveries);
            Save(database, attempts);
        }
    }

    // 以一次嘗試結束投遞。結果未知的也停止重試，否則排程會再送一次。
    static void Deliver(Delivery delivery, int id, bool unknown, List<Delivery> deliveries, List<DeliveryAttempt> attempts)
    {
        SetId(delivery, id);
        var (began, settled) = (delivery.ScheduledAtUtc, delivery.ScheduledAtUtc.AddSeconds(1));
        var attempt = delivery.Begin(began);
        delivery.Finish(unknown ? DeliveryStatus.Unknown : DeliveryStatus.Sent, unknown ? "Timeout" : null, settled);
        delivery.Stop();
        attempt.Settle(settled, unknown ? SendOutcome.Unknown : SendOutcome.Sent, unknown ? SendFailure.Timeout : null);
        deliveries.Add(delivery);
        attempts.Add(attempt);
    }

    // 一次寫入留下的重送紀錄。回應依正式格式序列化，容量才能反映真實的保存成本。
    RequestRecord Request<T>(T response, DateTime at)
    {
        var bytes = new byte[48];
        _history.NextBytes(bytes);
        return new()
        {
            RequestId = new Guid(bytes.AsSpan(0, 16)).ToString(), ContentHash = Convert.ToHexString(bytes.AsSpan(16)),
            ResponseJson = JsonSerializer.Serialize(response, TodoJson.Options), CreatedAtUtc = at,
        };
    }

    // 寫入一批資料，累計筆數與增加的容量，並納入雜湊。SQLite 內建版本沒有 dbstat，因此以頁數的變化計算各表容量。
    void Save<T>(string database, List<T> rows) where T : class
    {
        using var db = Database.Context(database);
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        db.Database.OpenConnection();
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        var before = Pages(connection);
        db.AddRange(rows);
        db.SaveChanges();
        var table = db.Model.FindEntityType(typeof(T))!.GetTableName()!;
        Rows[table] = Rows.GetValueOrDefault(table) + rows.Count;
        TableBytes[table] = TableBytes.GetValueOrDefault(table) + Pages(connection) - before;
        foreach (var row in rows)
            _hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(row, TodoJson.Options));
    }

    // 資料庫目前的邏輯容量，包含尚在 WAL 的內容。
    static long Pages(SqliteConnection connection) =>
        Convert.ToInt64(Database.Execute(connection, "PRAGMA page_count")) * Convert.ToInt64(Database.Execute(connection, "PRAGMA page_size"));

    // 指定編號。編號由資料庫產生，實體刻意不開放設定，這裡為了預先推算結果而直接寫入。
    static void SetId<T>(T entity, int id) => typeof(T).GetProperty("Id")!.SetValue(entity, id);

    // 產生 0 至 count-1 的隨機排列，用來精確分配比例。
    static int[] Shuffle(Random random, int count)
    {
        var values = Enumerable.Range(0, count).ToArray();
        random.Shuffle(values);
        return values;
    }

    // 期限當天的台北日期，沒有期限時為 null。
    static DateOnly? DueDay(TodoTask task) =>
        task.DueDate ?? (task.DueAtUtc is { } at ? DateOnly.FromDateTime(at + Taipei) : null);

    // 排序用的期限界線，日期型為隔日零時。
    static DateTime Boundary(TodoTask task) => task.DueAtUtc ?? (task.DueDate is { } day ? day.AddDays(1).ToDateTime(TimeOnly.MinValue) - Taipei : DateTime.MaxValue);

    /// <summary>未結束的待辦。</summary>
    public IEnumerable<TodoTask> Open => Tasks.Where(t => t.Status is not (TodoStatus.Done or TodoStatus.Cancelled));

    /// <summary>清單的預期次序：依期限，沒有期限的在最後。</summary>
    public int[] Listed(Func<TodoTask, bool>? filter = null) =>
        [.. Tasks.Where(filter ?? (_ => true)).OrderBy(Boundary).ThenBy(t => t.Id).Select(t => t.Id)];

    /// <summary>標題、備註或專案包含關鍵字的待辦。</summary>
    public int[] Found(string keyword) => Listed(t => $"{t.Title}\n{t.Notes}\n{t.Project}".Contains(keyword, StringComparison.Ordinal));

    /// <summary>摘要各組的預期內容。days 為涵蓋到幾天後。</summary>
    public Dictionary<string, int[]> Summary(int days)
    {
        var to = _today.AddDays(days);
        return Open.Select(task => (Task: task, Group: DueDay(task) switch
        {
            { } due when due > to => null,
            _ when task.Status == TodoStatus.Waiting => "waiting",
            { } due when due < _today || task.DueAtUtc < _now => "overdue",
            not null => "dueInPeriod",
            _ when task.Status == TodoStatus.InProgress => "inProgress",
            _ when task.ReviewDate <= to => "review",
            _ when task.ReviewDate is null && task.Status is (TodoStatus.Inbox or TodoStatus.Todo) => "noDue",
            _ => null,
        })).Where(t => t.Group is not null).GroupBy(t => t.Group!).ToDictionary(g => g.Key,
            g => g.OrderByDescending(t => t.Task.Priority).ThenBy(t => Boundary(t.Task)).ThenBy(t => t.Task.Id).Select(t => t.Task.Id).ToArray());
    }

    /// <summary>指定狀態的提醒，依時間再依編號。</summary>
    public Reminder[] Reminders(ReminderStatus status) => [.. _reminders.Where(r => r.Status == status).OrderBy(r => r.RemindAtUtc).ThenBy(r => r.Id)];

    /// <summary>有提醒原話但沒有提醒的待辦，每一頁提醒都會附上。</summary>
    public IReadOnlyCollection<int> Hints => _hints;
}
