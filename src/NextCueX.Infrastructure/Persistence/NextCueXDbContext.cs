using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using NextCueX.Core;

namespace NextCueX.Infrastructure;

public sealed class NextCueXDbContext(DbContextOptions<NextCueXDbContext> options) : DbContext(options)
{
    public DbSet<TodoTask> Tasks => Set<TodoTask>();
    public DbSet<TaskEvent> TaskEvents => Set<TaskEvent>();
    public DbSet<Reminder> Reminders => Set<Reminder>();
    public DbSet<Delivery> Deliveries => Set<Delivery>();
    public DbSet<DeliveryAttempt> DeliveryAttempts => Set<DeliveryAttempt>();
    public DbSet<RequestRecord> RequestRecords => Set<RequestRecord>();
    public DbSet<Client> Clients => Set<Client>();
    public DbSet<ClientSetup> ClientSetups => Set<ClientSetup>();
    public DbSet<NotificationChannel> NotificationSettings => Set<NotificationChannel>();
    public DbSet<NotificationSetup> NotificationSetups => Set<NotificationSetup>();
    public DbSet<SummarySettings> SummarySettings => Set<SummarySettings>();
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();
    public DbSet<AdminRequest> AdminRequests => Set<AdminRequest>();
    public DbSet<IdentityUser> AdminUsers => Set<IdentityUser>();

    // 列舉以文字儲存，日後調整列舉順序不會改變既有資料的意義。
    protected override void ConfigureConventions(ModelConfigurationBuilder configuration)
    {
        configuration.Properties<DateTime>().HaveConversion<UtcConverter>();
        configuration.Properties<TodoStatus>().HaveConversion<string>();
        configuration.Properties<TodoPriority>().HaveConversion<string>();
        configuration.Properties<ReminderStatus>().HaveConversion<string>();
        configuration.Properties<DeliveryKind>().HaveConversion<string>();
        configuration.Properties<DeliveryStatus>().HaveConversion<string>();
        configuration.Properties<SendOutcome>().HaveConversion<string>();
        configuration.Properties<SendFailure>().HaveConversion<string>();
        configuration.Properties<SkipReason>().HaveConversion<string>();
        configuration.Properties<SummaryPlan>().HaveConversion<PlanConverter>();
        configuration.Properties<ClientAuth>().HaveConversion<string>();
        configuration.Properties<ClientAccess>().HaveConversion<string>();
        configuration.Properties<AuditAction>().HaveConversion<string>();
    }

    // 定義鍵、唯一性與查詢索引。欄位間的規則由 Core 負責，不在此重複。
    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<TodoTask>(task =>
        {
            task.HasIndex(t => t.SourceId).IsUnique();
            task.HasIndex(t => t.DueOrderUtc);
        });
        model.Entity<TaskEvent>(taskEvent =>
        {
            taskEvent.HasOne<TodoTask>().WithMany().HasForeignKey(e => e.TaskId).OnDelete(DeleteBehavior.Restrict);
            taskEvent.HasIndex(e => new { e.TaskId, e.Version }).IsUnique();
        });
        model.Entity<Reminder>(reminder =>
        {
            reminder.HasOne<TodoTask>().WithMany().HasForeignKey(r => r.TaskId).OnDelete(DeleteBehavior.Restrict);
            reminder.HasIndex(r => new { r.Status, r.RemindAtUtc });
        });
        model.Entity<Delivery>(delivery =>
        {
            delivery.HasOne<Reminder>().WithMany().HasForeignKey(d => d.ReminderId).OnDelete(DeleteBehavior.Restrict);
            delivery.HasIndex(d => d.Key).IsUnique();
            delivery.HasIndex(d => d.NextAttemptAtUtc);
        });
        model.Entity<DeliveryAttempt>(attempt =>
        {
            attempt.HasOne<Delivery>().WithMany().HasForeignKey(a => a.DeliveryId).OnDelete(DeleteBehavior.Restrict);
            attempt.HasIndex(a => new { a.DeliveryId, a.Number }).IsUnique();
            attempt.HasIndex(a => a.SettledAtUtc);
        });
        model.Entity<RequestRecord>().HasKey(r => r.RequestId);
        model.Entity<Client>(client =>
        {
            client.HasIndex(c => c.NameKey).IsUnique();
            client.HasIndex(c => c.TokenHash).IsUnique();
            client.HasIndex(c => c.Audience).IsUnique();
        });
        model.Entity<ClientSetup>().Property(s => s.Id).ValueGeneratedNever();
        model.Entity<NotificationChannel>().Property(c => c.Id).ValueGeneratedNever();
        model.Entity<NotificationSetup>().Property(s => s.Id).ValueGeneratedNever();
        model.Entity<SummarySettings>().Property(s => s.Id).ValueGeneratedNever();
        model.Entity<AdminRequest>().HasKey(r => r.RequestId);
        // 只有一位以密碼登入的管理員，不建立用不到的信箱、電話與鎖定欄位。
        model.Entity<IdentityUser>(user =>
        {
            user.HasIndex(u => u.NormalizedUserName).IsUnique();
            user.Property(u => u.ConcurrencyStamp).IsConcurrencyToken();
            user.Ignore(u => u.Email).Ignore(u => u.NormalizedEmail).Ignore(u => u.EmailConfirmed);
            user.Ignore(u => u.PhoneNumber).Ignore(u => u.PhoneNumberConfirmed).Ignore(u => u.TwoFactorEnabled);
            user.Ignore(u => u.LockoutEnd).Ignore(u => u.LockoutEnabled).Ignore(u => u.AccessFailedCount);
        });
    }

    /// <summary>每種報別存成一欄 JSON，只會整份讀寫，不需要逐欄查詢。</summary>
    sealed class PlanConverter() : ValueConverter<SummaryPlan, string>(
        plan => JsonSerializer.Serialize(plan, TodoJson.Options), text => JsonSerializer.Deserialize<SummaryPlan>(text, TodoJson.Options)!);

    /// <summary>固定以帶 Z 的 ISO 8601 儲存。同長度的文字可直接排序，用其他工具開啟時也不會誤認時區。</summary>
    sealed class UtcConverter() : ValueConverter<DateTime, string>(
        value => value.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        text => DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal));
}
