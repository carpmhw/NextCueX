using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NextCueX.Core;
using NextCueX.Infrastructure;

namespace NextCueX.Host;

/// <summary>只能在主機上執行的管理命令。輸出給操作者看，不經過日誌，因此可顯示待辦標題。</summary>
public static class AdminCommands
{
    const string Usage = """
        用法：
          backup                        立即備份
          import [--commit]             由標準輸入讀取 TODO.md 並預覽，加上 --commit 才寫入
          restore <檔名|-> [--replace]  還原備份，- 代表由標準輸入讀取
          purge <編號> [檔案或目錄…]    永久清除一筆待辦，並檢查指定的檔案是否仍含舊內容
          compact                       重整資料庫，清掉已刪除內容在檔案中的殘留
          import-clients                將 NextCueX:Clients 一次性匯入資料庫，完成後不再使用該設定
          admin-init <密碼檔|->         建立後台管理員，- 代表由標準輸入讀取密碼
          admin-password <密碼檔|->     忘記密碼時重設，所有登入隨之失效
          reset-notifications           金鑰無法找回時清除通知憑證並停用通知，之後在後台重填
        """;

    // 判斷啟動參數是否為管理命令。不認得的命令也算，才會顯示用法，而不是意外啟動第二個服務。
    public static bool IsCommand(string[] args) => args is [var first, ..] && !first.StartsWith('-');

    // 執行命令。結束碼 0 為成功，1 為未完成，2 為用法錯誤。
    public static int Run(string[] args, StoragePaths paths, IConfiguration configuration, TimeProvider clock, Stream input, TextWriter output)
    {
        try
        {
            if (args[0] is "backup" or "import" or "purge" or "compact" or "admin-password" or "reset-notifications" && !File.Exists(paths.Database))
                throw new InvalidOperationException("找不到資料庫，請先啟動一次服務。");
            switch (args)
            {
                case ["backup"]:
                    output.WriteLine($"備份完成：{Path.GetFileName(new BackupStore(paths, clock).Create("manual").Path)}");
                    return 0;
                case ["import"]:
                case ["import", "--commit"]:
                    return Import(args.Length == 2, paths, clock, input, output);
                case ["restore", var name]:
                    return Restore(name, false, paths, clock, input, output);
                case ["restore", var name, "--replace"]:
                    return Restore(name, true, paths, clock, input, output);
                case ["purge", var text, .. var others] when int.TryParse(text, out var id):
                    return Purge(id, others, paths, input, output);
                case ["compact"]:
                    Maintenance.Compact(paths);
                    output.WriteLine("已重整資料庫。");
                    return 0;
                case ["import-clients"]:
                    RequireStopped(paths);
                    output.WriteLine(LegacyClients.Import(paths, clock, configuration) is { } count
                        ? $"已匯入 {count} 個 Client，之後以資料庫為準。確認可用後，請從部署設定移除 NextCueX:Clients。"
                        : "先前已完成匯入，資料未變更。");
                    return 0;
                case ["admin-init", var file]:
                    return InitializeAdmin(ReadPassword(file, input), paths, configuration, clock, output);
                case ["admin-password", var file]:
                    return ResetPassword(ReadPassword(file, input), paths, clock, output);
                case ["reset-notifications"]:
                    RequireStopped(paths);
                    output.WriteLine(NotificationImport.Reset(paths, clock)
                        ? "已清除通知憑證並停用通知，待辦與提醒不受影響。請啟動服務，在後台的「通知設定」重填憑證，測試後再啟用。"
                        : "沒有已保存的通知憑證，資料未變更。");
                    return 0;
                default:
                    output.WriteLine(Usage);
                    return 2;
            }
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException or SqliteException or IOException
            or UnauthorizedAccessException or DbUpdateException or DecoderFallbackException or TodoException)
        {
            output.WriteLine($"失敗：{error.Message}");
            return 1;
        }
    }

    // 確認服務已停止。執行中的舊版服務可能在升級期間繼續寫入，執行中的新版則仍保有登入。
    static void RequireStopped(StoragePaths paths)
    {
        if (!File.Exists(paths.Database))
            return;
        using var connection = Database.Open(paths.Database);
        Database.RequireExclusive(connection);
    }

    // 讀取密碼並檢查長度。不接受以參數提供，因為會留在命令紀錄與程序清單。
    static string ReadPassword(string file, Stream input)
    {
        if (file != "-" && !OperatingSystem.IsWindows() && (File.GetUnixFileMode(file) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
            throw new InvalidOperationException("密碼檔的權限過寬，請先執行 chmod 600，只允許擁有者讀寫。");
        using var reader = file == "-" ? new StreamReader(input) : new StreamReader(file);
        var password = reader.ReadToEnd().TrimEnd('\r', '\n');
        AdminAccount.CheckLength(password);
        return password;
    }

    // 建立管理員。全新安裝沒有舊設定可匯入，同時以空名單完成初始化。
    static int InitializeAdmin(string password, StoragePaths paths, IConfiguration configuration, TimeProvider clock, TextWriter output)
    {
        RequireStopped(paths);
        if (!ClientImport.IsCompleted(paths))
        {
            if (LegacyClients.IsConfigured(configuration))
                throw new InvalidOperationException("部署設定仍有尚未匯入的 NextCueX:Clients，請先執行 import-clients。");
            ClientImport.Complete(paths, clock, [], AuditAction.ImportClients);
            output.WriteLine("Client 名單目前為空，請由後台建立第一個。");
        }
        AdminAccount.RunOffline(paths, clock, AuditAction.Initialize, async account =>
        {
            if (await account.FindAsync() is not null)
                throw new InvalidOperationException("管理員已存在。忘記密碼時請執行 admin-password。");
            await account.CreateAsync(password);
        });
        output.WriteLine($"已建立管理員 {AuditEntry.Admin}。請刪除密碼檔，並啟動服務後登入。");
        return 0;
    }

    // 離線重設密碼。
    static int ResetPassword(string password, StoragePaths paths, TimeProvider clock, TextWriter output)
    {
        RequireStopped(paths);
        AdminAccount.RunOffline(paths, clock, AuditAction.ResetPassword, async account =>
            await account.SetPasswordAsync(await account.FindAsync()
                ?? throw new InvalidOperationException("尚未建立管理員，請執行 admin-init。"), password));
        output.WriteLine("已重設管理員密碼，先前的登入全部失效。請刪除密碼檔。");
        return 0;
    }

    // 預覽並視需要寫入。有任何問題時不備份也不寫入。
    static int Import(bool commit, StoragePaths paths, TimeProvider clock, Stream input, TextWriter output)
    {
        // 編碼錯誤時停止，否則亂碼會被當成正常內容寫入。
        using var reader = new StreamReader(input, new UTF8Encoding(false, throwOnInvalidBytes: true));
        var text = reader.ReadToEnd();
        using var db = Database.Context(paths.Database);
        Database.RejectNewer(db);
        if (db.Database.GetPendingMigrations().Any())
            throw new InvalidOperationException("資料庫尚未升級，請先啟動一次服務。");

        var plan = TaskImport.PlanAsync(db, text).GetAwaiter().GetResult();
        foreach (var (line, task, category) in plan.Items)
            output.WriteLine($"{category}　第 {line} 行　{task.SourceId}　{task.Title}　{task.Status}{Describe(task)}");
        foreach (var (line, reason) in plan.Errors)
            output.WriteLine($"無效　第 {line} 行　{reason}");
        output.WriteLine($"新增 {plan.Count(ImportCategory.新增)}、已存在 {plan.Count(ImportCategory.已存在)}、"
            + $"衝突 {plan.Count(ImportCategory.衝突)}、無效 {plan.Errors.Select(e => e.Line).Distinct().Count()}");
        if (!plan.CanCommit)
        {
            output.WriteLine("有衝突或無效內容，整批不寫入。請修正來源後重試。");
            return 1;
        }
        if (!commit)
        {
            output.WriteLine("僅預覽，尚未寫入。");
            return 0;
        }
        if (plan.Count(ImportCategory.新增) == 0)
        {
            output.WriteLine("沒有需要新增的事項。");
            return 0;
        }
        output.WriteLine($"匯入前備份：{Path.GetFileName(new BackupStore(paths, clock).Create("pre-import").Path)}");
        var now = clock.GetUtcNow().UtcDateTime;
        var added = TaskImport.CommitAsync(db, text, now).GetAwaiter().GetResult();
        output.WriteLine($"已匯入 {added} 筆並逐筆核對，資料庫現有 {db.Tasks.Count()} 筆待辦。");
        return 0;
    }

    // 預覽時列出容易遺失的時間欄位，供使用者對照來源。
    static string Describe(TodoTask task)
    {
        var view = TaskView.From(task, task.CreatedAtUtc);
        return string.Concat(new[]
        {
            view.DueDate is { } due ? $"期限 {due:yyyy-MM-dd}（{view.DueWeekday}）" : view.DueAt is { } at ? $"期限 {at:yyyy-MM-dd HH:mm}（{view.DueWeekday}）" : null,
            view.ReviewDate is { } review ? $"回顧 {review:yyyy-MM-dd}" : null,
            view.DateHint is { } hint ? $"原話「{hint}」" : null,
            view.RemindHint is { } remind ? $"提醒「{remind}」" : null,
            view.Notes is { } notes ? $"備註 {notes.Split('\n').Length} 行" : null,
        }.Where(part => part is not null).Select(part => $"　{part}"));
    }

    // 還原備份並回報筆數與 Client。備份之後的撤銷不在其中，因此列出名單供開放服務前核對。
    static int Restore(string name, bool replace, StoragePaths paths, TimeProvider clock, Stream input, TextWriter output)
    {
        using var source = name == "-" ? input : File.OpenRead(Path.Combine(paths.Backups, name));
        var (tasks, events) = Maintenance.Restore(paths, source, replace, clock.GetUtcNow().UtcDateTime);
        output.WriteLine($"還原完成，完整性檢查通過：待辦 {tasks} 筆、歷程 {events} 筆。");
        DescribeNotifications(paths, output);
        if (!ClientImport.IsCompleted(paths))
        {
            output.WriteLine("這份備份沒有 Client 名單，啟動時會重新匯入部署設定的 NextCueX:Clients。請先移除其中已撤銷的客戶端。");
            return 0;
        }
        using var db = Database.Context(paths.Database);
        output.WriteLine("備份中的 Client：");
        foreach (var client in db.Clients.OrderBy(c => c.Id))
        {
            output.WriteLine($"  {client.Name}　{(client.Auth == ClientAuth.Bearer ? "Bearer Token" : "Cloudflare Access")}　"
                + $"{(client.Access == ClientAccess.ReadWrite ? "讀寫" : "唯讀")}　{(client.Enabled ? "啟用中" : "已停用")}");
        }
        output.WriteLine("備份之後撤銷的權限、憑證與舊的管理密碼可能已經恢復。請核對並重新撤銷後，再開放外部連線。");
        return 0;
    }

    // 說明還原後會把通知送到哪裡。備份中的提醒可能早已送過，因此提示先隔離核對。
    static void DescribeNotifications(StoragePaths paths, TextWriter output)
    {
        if (!NotificationImport.IsCompleted(paths))
        {
            output.WriteLine("這份備份沒有通知設定，解除隔離後會重新移入部署設定的 NextCueX:Ntfy，未設定則停用通知。");
            output.WriteLine("沒有 NextCueX:Ntfy 卻開啟早報或週報時會拒絕啟動，請先移除 NextCueX:Summary，在後台完成「通知設定」後，到「摘要排程」開啟。");
            return;
        }
        using var db = Database.Context(paths.Database);
        var channel = db.NotificationSettings.Single();
        if (channel.Url is null)
            return;
        // 結果未知的提醒只有仍在重試時才會再送出
        var pending = db.Reminders.Count(r => r.Status == ReminderStatus.Pending
            || (r.Status == ReminderStatus.Unknown && db.Deliveries.Any(d => d.ReminderId == r.Id && d.NextAttemptAtUtc != null)));
        output.WriteLine($"通知設定：{(channel.Enabled ? "啟用中" : "已停用")}，目的地 {channel.Url}，主題 {channel.Topic}，待送 {pending} 筆。");
        if (!SqliteSummaryStore.IsSaved(paths))
            output.WriteLine("這份備份沒有摘要排程，早報與週報會依部署設定的 NextCueX:Summary，未設定則關閉。需要時請在後台的「摘要排程」重新設定。");
        output.WriteLine("啟動前請還原對應的金鑰，並先以 NextCueX__NotificationIsolation=true 啟動核對，避免送出過時的提醒或沿用已撤銷的憑證。");
    }

    // 顯示標題並要求再次輸入編號。備註可能就是機密，因此不顯示。
    static int Purge(int id, string[] others, StoragePaths paths, Stream input, TextWriter output)
    {
        if (Maintenance.FindTitle(paths, id) is not { } title)
            throw new InvalidOperationException($"找不到編號 {id} 的待辦。");
        output.WriteLine($"即將永久清除 #{id}「{title}」，包含歷程與請求紀錄，無法復原。");
        output.Write($"再次輸入編號 {id} 以確認，其他輸入則取消：");
        output.Flush();
        using var reader = new StreamReader(input);
        if (reader.ReadLine()?.Trim() != $"{id}")
        {
            output.WriteLine("已取消，資料未變更。");
            return 1;
        }

        var (sourceId, remaining, compacted) = Maintenance.Purge(paths, id, others);
        output.WriteLine(compacted ? $"已清除 #{id} 並重整資料庫。"
            : $"已刪除 #{id}，但資料庫尚未重整，檔案中可能仍有殘留。請釋出磁碟空間後執行 compact。");
        output.WriteLine(remaining.Count == 0 ? "檢查過的備份與檔案都不含此事項。" : "下列檔案仍含或可能含有舊內容，請自行決定是否刪除：");
        foreach (var path in remaining)
            output.WriteLine($"  {path}");
        output.WriteLine("若已啟用手機提醒，ntfy 與手機可能仍有含標題的通知，處理方式見 guides/operations.md「清除誤存的機密」。");
        output.WriteLine("另一台裝置上的同名備份也含有相同內容，須另外處理。");
        if (sourceId is not null)
            output.WriteLine($"此事項由 TODO.md 匯入（{sourceId}），原檔與其副本仍有內容，再次匯入會重新建立。");
        output.WriteLine("若內容是密碼或憑證，請立即更換，清除無法撤回已經外洩的內容。");
        return compacted ? 0 : 1;
    }
}
