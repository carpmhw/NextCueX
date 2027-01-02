using System.Text.Json;

namespace NextCueX.Core;

// 待辦回顧：每次依一項規則找出值得整理的事項，並附上可核對的依據。
public sealed partial class TaskService
{
    const int StaleDays = 14;
    const int WaitingDays = 7;
    const int DueSoonDays = 2;

    static readonly TodoStatus[] OpenStatuses = [.. Enum.GetValues<TodoStatus>().Except([TodoStatus.Done, TodoStatus.Cancelled])];

    // 依單一規則查詢並分頁，依編號排列。資料庫只縮小範圍，是否命中一律在此判斷，總數才會與內容一致。
    public async Task<ReviewPage> ReviewAsync(ReviewQuery query, CancellationToken ct)
    {
        var rule = query.Rule ?? throw TodoException.Invalid("缺少 rule。");
        CheckPage(query.Page, query.PageSize);
        var project = Blank(query.Project);
        if (rule == ReviewRule.Project && project is null)
            throw TodoException.Invalid("rule 為 Project 時須提供 project。");
        var (now, today) = LocalTime.Now(clock);
        var tasks = await store.ListForReviewAsync(rule switch
        {
            ReviewRule.Waiting => [TodoStatus.Waiting],
            ReviewRule.Inbox => [TodoStatus.Inbox],
            ReviewRule.CompletedThisWeek => [TodoStatus.Done],
            ReviewRule.Project => [.. OpenStatuses, TodoStatus.Done],
            _ => OpenStatuses,
        }, project, LocalTime.StartOfDayUtc(MondayOf(today), LocalTime.Default), now, ct);
        int[] ids = [.. tasks.Select(t => t.Id)];
        var waiting = rule == ReviewRule.Waiting
            ? (await store.ListStatusEventsAsync(ids, ct)).GroupBy(e => e.TaskId).ToDictionary(g => g.Key, WaitingStart)
            : [];
        var reminders = (rule == ReviewRule.DueWithoutReminder ? await store.ListPendingRemindersAsync(ids, now, ct) : []).ToLookup(r => r.TaskId);

        // 回傳命中的項目與依據，不符合規則者為 null。
        ReviewItem? Match(TodoTask task)
        {
            ReviewItem Item(string reason) => new(task.Id, task.Title, task.Project, task.Status, task.Version, reason);
            switch (rule)
            {
                case ReviewRule.Stale:
                    var idle = (now - task.UpdatedAtUtc).Days;
                    return idle >= StaleDays
                        ? Item($"最後異動已滿 {StaleDays} 天") with { Days = idle, LastChangedAt = ServiceTime(task.UpdatedAtUtc) } : null;
                case ReviewRule.Waiting:
                    return waiting.GetValueOrDefault(task.Id) is { } start && (now - start.OccurredAtUtc).Days is >= WaitingDays and var days
                        ? Item($"{(start.Type == TaskEvent.Imported ? "由匯入時起算，" : "")}連續等待已滿 {WaitingDays} 天") with
                        {
                            Days = days, WaitingSince = ServiceTime(start.OccurredAtUtc),
                        } : null;
                case ReviewRule.Inbox:
                    return Item("仍在收件匣");
                case ReviewRule.Hints:
                    return (task.DateHint ?? task.RemindHint) is null ? null : Item("留有時間原話") with
                    {
                        DateHint = task.DateHint, DateHintRecordedOn = task.DateHintRecordedOn,
                        RemindHint = task.RemindHint, RemindHintRecordedOn = task.RemindHintRecordedOn,
                    };
                case ReviewRule.NoDue:
                    return task.DueOrderUtc is null ? Item("沒有期限") : null;
                case ReviewRule.DueWithoutReminder:
                    var dueDay = task.DueDate ?? (task.DueAtUtc is { } at ? LocalTime.DateIn(at, LocalTime.Default) : null);
                    // 範圍以服務的日期判斷，逾期則依該筆待辦的時區：外地的昨天可能還沒過完，沒有逾期但也不在今天至後天
                    if (dueDay is null || dueDay < today || dueDay > today.AddDays(DueSoonDays) || task.IsOverdueAt(now))
                        return null;
                    // 日期型的界線是隔日零時，那一刻已不在期限內；精確期限則包含該時刻。
                    if (reminders[task.Id].Any(r => task.DueDate is null ? r.RemindAtUtc <= task.DueOrderUtc : r.RemindAtUtc < task.DueOrderUtc))
                        return null;
                    var view = TaskView.From(task, now);
                    return Item("期限前沒有等待送出的提醒") with { DueDate = view.DueDate, DueAt = view.DueAt, DueWeekday = view.DueWeekday };
                case ReviewRule.CompletedThisWeek or ReviewRule.Project when task.CompletedAtUtc is { } completed:
                    return Item("本週完成") with { CompletedAt = ServiceTime(completed) };
                default:
                    return Item("未結案");
            }
        }

        // 建立已滿一週，但歷程無法證明也無法否定已等待滿一週。匯入的事項可能在匯入前就開始等待，滿一週前同樣無法判斷。
        bool IsUndetermined(TodoTask task) => (now - task.CreatedAtUtc).Days >= WaitingDays
            && (waiting.GetValueOrDefault(task.Id) is not { } start
                || start.Type == TaskEvent.Imported && (now - start.OccurredAtUtc).Days < WaitingDays);

        var items = tasks.Select(Match).OfType<ReviewItem>().ToArray();
        return new(rule, [.. items.Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)], items.Length, query.Page, query.PageSize,
            rule == ReviewRule.Waiting ? tasks.Count(IsUndetermined) : null,
            rule == ReviewRule.DueWithoutReminder ? await notifications.IsEnabledAsync(ct) : null, today, LocalTime.Weekday(today));
    }

    // 由歷程找出開始目前這段等待的異動。最後一次狀態變更不是進入 Waiting 時，代表歷程不完整，不推測時間。
    static TaskEvent? WaitingStart(IEnumerable<TaskEvent> events)
    {
        foreach (var entry in events.OrderByDescending(e => e.Version))
        {
            var changes = JsonSerializer.Deserialize<Dictionary<string, FieldChange>>(entry.ChangesJson, TodoJson.Options)!;
            if (changes.TryGetValue("status", out var status))
                return status.To == nameof(TodoStatus.Waiting) ? entry : null;
        }
        return null;
    }

    // 依據的時間一律以服務時區顯示，使用者與 AI 不必再換算。
    static DateTimeOffset ServiceTime(DateTime utc) => TimeZoneInfo.ConvertTime(new DateTimeOffset(utc), LocalTime.Default);
}
