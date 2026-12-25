namespace NextCueX.Core;

// 日與週摘要，以及決定每筆待辦歸入哪一組的規則。
public sealed partial class TaskService
{
    // 產生日或週摘要。每筆只歸入第一個符合的分組，避免重複計數。
    public async Task<SummaryView> SummarizeAsync(DateOnly? date, SummaryRange range, CancellationToken ct)
    {
        var (now, today) = LocalTime.Now(clock);
        var from = LocalTime.CheckRange(date, "date") ?? today;
        var to = range == SummaryRange.Week ? from.AddDays((7 - (int)from.DayOfWeek) % 7) : from;
        // 查詢未來日期時，以該日開始的時刻判斷逾期，否則今天到該日之間到期的事項會無組可歸。
        var asOf = from > today ? LocalTime.StartOfDayUtc(from, LocalTime.Default) : now;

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
        return new(from, to, today, LocalTime.Weekday(today), [.. groups.Select((group, index) =>
        {
            var items = tasks[index]
                .OrderByDescending(t => t.Priority)
                .ThenBy(t => t.DueOrderUtc ?? DateTime.MaxValue)
                .ThenBy(t => t.Id)
                .Select(t => TaskView.From(t, asOf)).ToArray();
            return new SummaryGroup(group.Key, group.Label, items.Length, items);
        })]);
    }
}
