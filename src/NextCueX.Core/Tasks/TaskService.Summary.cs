namespace NextCueX.Core;

// 日與週摘要，以及決定每筆待辦歸入哪一組的規則。
public sealed partial class TaskService
{
    // 產生日或週摘要。每筆只歸入第一個符合的分組，避免重複計數。
    public Task<SummaryView> SummarizeAsync(DateOnly? date, SummaryRange range, CancellationToken ct) => SummarizeAsync(date, range, null, ct);

    // latest 為判斷逾期的最晚時刻，未提供時以現在判斷。
    async Task<SummaryView> SummarizeAsync(DateOnly? date, SummaryRange range, DateTime? latest, CancellationToken ct)
    {
        var (now, today) = LocalTime.Now(clock);
        var from = LocalTime.CheckRange(date, "date") ?? today;
        var to = range == SummaryRange.Week ? from.AddDays((7 - (int)from.DayOfWeek) % 7) : from;
        // 查詢未來日期時，以該日開始的時刻判斷逾期，否則今天到該日之間到期的事項會無組可歸。
        var asOf = from > today ? LocalTime.StartOfDayUtc(from, LocalTime.Default) : latest < now ? latest.Value : now;

        // 回傳分組索引，不列入摘要者為 null。
        int? GroupOf(TodoTask task)
        {
            var dueDay = task.DueDate ?? (task.DueAtUtc is { } at ? LocalTime.DateIn(at, LocalTime.Default) : null);
            if (dueDay > to)
                return null;
            if (task.Status == TodoStatus.Waiting)
                return 0;
            if (task.IsOverdueAt(asOf))
                return 1;
            if (dueDay is not null)
                return 2;
            if (task.Status == TodoStatus.InProgress)
                return 3;
            if (task.ReviewDate <= to)
                return 4;
            return task.Status is TodoStatus.Inbox or TodoStatus.Todo && task.ReviewDate is null ? 5 : null;
        }

        var tasks = (await store.ListOpenAsync(ct)).ToLookup(GroupOf);
        (string Key, string Label)[] groups =
            [("waiting", "等待中"), ("overdue", "逾期"), ("dueInPeriod", "期間內到期"), ("inProgress", "進行中"), ("review", "待回顧"), ("noDue", "無期限")];
        return new(from, to, today, LocalTime.Weekday(today), ToGroups(groups, tasks, asOf));
    }

    // 產生排定於指定日期的摘要通知內容。只供通知與預覽使用，REST 與 MCP 的摘要不變。
    // 跨過午夜才送出時以當日最後一秒判斷，當日到期的事項才不會變成逾期。
    public Task<SummaryView> SummarizeForAsync(DeliveryKind kind, DateOnly day, CancellationToken ct)
    {
        var last = LocalTime.StartOfDayUtc(day.AddDays(1), LocalTime.Default).AddSeconds(-1);
        return kind switch
        {
            DeliveryKind.Evening => SummarizeEveningAsync(day, last, ct),
            DeliveryKind.Weekly => SummarizeAsync(SummaryMessage.PeriodOf(kind, day).From, SummaryRange.Week, ct),
            _ => SummarizeAsync(day, SummaryRange.Day, last, ct),
        };
    }

    // 當日的完成、逾期與到期未完成。last 為當日最後一秒。
    async Task<SummaryView> SummarizeEveningAsync(DateOnly day, DateTime last, CancellationToken ct)
    {
        var (now, today) = LocalTime.Now(clock);
        var asOf = now < last ? now : last;
        var tasks = (await store.ListForReviewAsync([.. Enum.GetValues<TodoStatus>().Where(s => s != TodoStatus.Cancelled)], null,
            LocalTime.StartOfDayUtc(day, LocalTime.Default), last, ct)).ToLookup(int? (task) =>
                task.IsClosed ? 0
                : task.IsOverdueAt(asOf) ? 1
                : (task.DueDate ?? (task.DueAtUtc is { } at ? LocalTime.DateIn(at, LocalTime.Default) : null)) == day ? 2 : null);
        return new(day, day, today, LocalTime.Weekday(today),
            ToGroups([("completed", "當日完成"), ("overdue", "逾期"), ("dueToday", "當日到期未完成")], tasks, asOf));
    }

    // 依分組索引組成清單，各組以優先度、期限、編號排序。
    static SummaryGroup[] ToGroups((string Key, string Label)[] groups, ILookup<int?, TodoTask> tasks, DateTime asOf) => [.. groups.Select((group, index) =>
    {
        var items = tasks[index]
            .OrderByDescending(t => t.Priority)
            .ThenBy(t => t.DueOrderUtc ?? DateTime.MaxValue)
            .ThenBy(t => t.Id)
            .Select(t => TaskView.From(t, asOf)).ToArray();
        return new SummaryGroup(group.Key, group.Label, items.Length, items);
    })];
}
