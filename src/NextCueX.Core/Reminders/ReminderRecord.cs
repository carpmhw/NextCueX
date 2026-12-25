namespace NextCueX.Core;

public sealed record ReminderRecord(Reminder Reminder, string TaskTitle, IReadOnlyList<Delivery> Deliveries);
