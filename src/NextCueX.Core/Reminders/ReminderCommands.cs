namespace NextCueX.Core;

public sealed record CreateReminder(string? RequestId, int? TaskId, string? RemindAt);

public sealed record UpdateReminder(string? RequestId, int? ExpectedVersion, string? RemindAt = null, bool? Cancel = null);

public sealed record ReminderQuery(
    int? TaskId = null, IReadOnlyList<ReminderStatus>? Statuses = null, DateOnly? From = null, DateOnly? To = null, int Page = 1, int PageSize = 50);
