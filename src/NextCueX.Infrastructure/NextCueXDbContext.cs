using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using NextCueX.Core;

namespace NextCueX.Infrastructure;

public sealed class NextCueXDbContext(DbContextOptions<NextCueXDbContext> options) : DbContext(options)
{
    public DbSet<TodoTask> Tasks => Set<TodoTask>();
    public DbSet<TaskEvent> TaskEvents => Set<TaskEvent>();
    public DbSet<RequestRecord> RequestRecords => Set<RequestRecord>();

    // 列舉以文字儲存，日後調整列舉順序不會改變既有資料的意義。
    protected override void ConfigureConventions(ModelConfigurationBuilder configuration)
    {
        configuration.Properties<DateTime>().HaveConversion<UtcConverter>();
        configuration.Properties<TodoStatus>().HaveConversion<string>();
        configuration.Properties<TodoPriority>().HaveConversion<string>();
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
        model.Entity<RequestRecord>().HasKey(r => r.RequestId);
    }

    /// <summary>固定以帶 Z 的 ISO 8601 儲存。同長度的文字可直接排序，用其他工具開啟時也不會誤認時區。</summary>
    sealed class UtcConverter() : ValueConverter<DateTime, string>(
        value => value.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        text => DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal));
}
