namespace NextCueX.Core;

// 摘要排程的查詢、修改、預覽與試送。
public sealed partial class NotificationService
{
    public const string SummaryTarget = "摘要排程";

    // 讀取目前的排程。
    public async Task<SummarySettingsView> GetSummariesAsync(CancellationToken ct) => SummarySettingsView.From(await summaries.GetAsync(ct), options.Isolated);

    // 修改排程，下一輪檢查即套用。關閉的報別同時停止待重試的投遞，已在送出的仍依實際結果結算。
    public Task<SummarySettingsView> UpdateSummariesAsync(UpdateSummaries command, CancellationToken ct) =>
        WriteAsync(AuditAction.UpdateSummaries, SummaryTarget, command.RequestId, command with { RequestId = null }, async (session, now) =>
        {
            var settings = await session.GetSummariesAsync(ct);
            CheckVersion(settings.Version, command.ExpectedVersion, SummaryTarget);
            var detail = settings.Apply(command);
            foreach (var delivery in await session.ListOpenDeliveriesAsync([.. SummarySettings.Kinds.Where(kind => !settings.PlanOf(kind).Enabled)], ct))
                delivery.Stop();
            return (SummarySettingsView.From(settings, options.Isolated), NewEntry(AuditAction.UpdateSummaries, SummaryTarget, now, detail));
        }, ct);

    // 以今天與目前的待辦計算內容概況，只回傳筆數，不把標題帶入管理介面。
    public async Task<SummaryPreview> PreviewSummaryAsync(DeliveryKind kind, CancellationToken ct)
    {
        var plan = (await summaries.GetAsync(ct)).PlanOf(kind);
        var (_, today) = LocalTime.Now(clock);
        var summary = await tasks.SummarizeForAsync(kind, today, ct);
        var groups = summary.Groups.Where(g => g.Count > 0).Select(g => new SummaryPreviewGroup(g.Label, g.Count)).ToArray();
        return new(kind, today, summary.From, summary.To, groups, groups.Sum(g => g.Count), plan.SkipEmpty);
    }

    // 發布一則模擬摘要。內容為固定的假資料，不建立投遞，因此不影響正式期別與重試。通知停用時不送出。
    public Task<NotificationTestResult> SendSummaryTestAsync(TestSummary command, CancellationToken ct)
    {
        var (name, (title, message)) = (SummaryMessage.NameOf(command.Kind), SummaryMessage.Sample(command.Kind, LocalTime.Now(clock).Today));
        return TestAsync(AuditAction.SendTestSummary, SummaryTarget, command.RequestId, command.ExpectedVersion, new { command.ExpectedVersion, command.Kind },
            channel => channel.Enabled ? $"{name}範例；{AuditTarget}版本 {channel.Version}"
                : throw new TodoException(TodoErrorKind.Conflict, "NOTIFY_DISABLED", "通知已停用，請先在「通知設定」啟用。"),
            target => tester.PublishSampleAsync(target, title, message), ct);
    }
}
