namespace NextCueX.Core;

/// <summary>部署設定是否已提供 Cloudflare 團隊。未提供時不可建立登入用的 Client，避免建立後無法使用。</summary>
public sealed record ClientOptions(bool LoginAvailable);

/// <summary>管理員對 Client 的所有查詢與異動。成功的異動與紀錄同時提交，失敗的另外記錄代碼。</summary>
public sealed class ClientService(IClientStore store, ClientOptions options, TimeProvider clock)
{
    // 列出全部 Client 與統計。兩者來自同一次讀取，畫面才會一致。
    public async Task<ClientList> ListAsync(CancellationToken ct)
    {
        var clients = await store.ListAsync(ct);
        var now = LocalTime.Now(clock).Utc;
        var enabled = clients.Where(c => c.Enabled).ToArray();
        return new([.. clients.Select(c => ClientDetail.From(c, now))], clients.Count, enabled.Length, clients.Count - enabled.Length,
            enabled.Count(c => c.Access == ClientAccess.ReadWrite));
    }

    // 由新到舊列出管理紀錄。
    public Task<IReadOnlyList<AuditEntry>> ListAuditAsync(int? before, int limit, CancellationToken ct) =>
        limit is < 1 or > 100 ? throw TodoException.Invalid("limit 須為 1 至 100。") : store.ListAuditAsync(before, limit, ct);

    // 記錄登入、登出等不涉及 Client 的操作。
    public Task RecordAsync(AuditAction action, string? target, string result) =>
        store.RecordAsync(new() { OccurredAtUtc = LocalTime.Now(clock).Utc, Action = action, Target = target, Result = result });

    // 建立 Client。token 在交易外保留，不隨結果寫入請求紀錄，因此重送時拿不到。
    // content 的新欄位只能加在最後，舊版的請求雜湊才不會改變。
    public async Task<ClientResult> CreateAsync(CreateClient command, CancellationToken ct)
    {
        string? token = null;
        var content = new { command.Name, command.Auth, command.Access, command.Audience, command.Email, command.ExpiresAt, command.Purpose, command.Device };
        var result = await WriteAsync(AuditAction.CreateClient, command.RequestId, null, content, async (session, clients, now) =>
        {
            var settings = ClientRules.Check(new(command.Name, command.Auth, command.Access, command.Audience, command.Email, command.Purpose, command.Device),
                clients, options.LoginAvailable);
            if (settings.Auth != ClientAuth.Bearer && command.ExpiresAt is not null)
                throw new TodoException(TodoErrorKind.Validation, "CLIENT_AUTH_INVALID", "expiresAt 只適用於 Bearer，登入的效期由 Cloudflare 管理。");
            var expiresAt = ClientRules.CheckExpiry(command.ExpiresAt, now);
            if (settings.Auth == ClientAuth.Bearer)
                token = ClientToken.New();
            var client = token is null ? Client.Create(settings, null, now) : Client.Create(settings, ClientToken.Hash(token), now, issuedAtUtc: now, expiresAt);
            await session.AddAsync(client, ct);
            return (client, $"權限 {Label(client.Access)}");
        }, ct);
        return result with { Token = token };
    }

    // 修改名稱、權限、登入設定或備註。
    public Task<ClientResult> UpdateAsync(int id, UpdateClient command, CancellationToken ct)
    {
        var content = new { command.ExpectedVersion, command.Name, command.Access, command.Audience, command.Email, command.Purpose, command.Device };
        return WriteAsync(AuditAction.UpdateClient, command.RequestId, id, content, (_, clients, _) =>
        {
            var client = Find(clients, id, command.ExpectedVersion);
            var before = ClientView.From(client);
            var (purpose, device) = (client.Purpose, client.Device);
            client.Apply(ClientRules.Check(
                new(command.Name ?? client.Name, client.Auth, command.Access ?? client.Access, command.Audience ?? client.Audience, command.Email ?? client.Email,
                    command.Purpose ?? client.Purpose, command.Device ?? client.Device),
                clients.Where(c => c != client), options.LoginAvailable));
            // 紀錄只註明 AUD、信箱與備註已更換，不保存內容。
            var changes = string.Join('；', new[]
            {
                client.Name != before.Name ? $"名稱 {before.Name} → {client.Name}" : null,
                client.Access != before.Access ? $"權限 {Label(before.Access)} → {Label(client.Access)}" : null,
                client.Audience != before.Audience ? "AUD 已更換" : null,
                client.Email != before.Email ? "信箱已更換" : null,
                client.Purpose != purpose ? "用途已更新" : null,
                client.Device != device ? "裝置備註已更新" : null,
            }.OfType<string>());
            return changes.Length > 0 ? Task.FromResult((client, (string?)changes)) : throw TodoException.Invalid("沒有任何變更。");
        }, ct);
    }

    // 啟用或停用，沿用原有權限與憑證。缺少團隊設定時不可啟用登入用的 Client，否則下次啟動會被拒絕。
    public Task<ClientResult> SetEnabledAsync(int id, SetClientEnabled command, CancellationToken ct)
    {
        var enabled = command.Enabled ?? throw TodoException.Invalid("缺少 enabled。");
        return WriteAsync(enabled ? AuditAction.EnableClient : AuditAction.DisableClient, command.RequestId, id,
            new { command.ExpectedVersion, enabled }, (_, clients, _) =>
            {
                var client = Find(clients, id, command.ExpectedVersion);
                if (enabled)
                    ClientRules.Check(new(client.Name, client.Auth, client.Access, client.Audience, client.Email), clients.Where(c => c != client), options.LoginAvailable);
                client.SetEnabled(enabled);
                return Task.FromResult((client, (string?)null));
            }, ct);
    }

    // 換上新 token 與期限，舊值在提交後立即失效。回應遺失時只能再重設一次。
    public async Task<ClientResult> ResetTokenAsync(int id, ResetClientToken command, CancellationToken ct)
    {
        string? token = null;
        var result = await WriteAsync(AuditAction.ResetToken, command.RequestId, id, new { command.ExpectedVersion, command.ExpiresAt }, (_, clients, now) =>
        {
            var client = Find(clients, id, command.ExpectedVersion);
            if (client.Auth != ClientAuth.Bearer)
                throw new TodoException(TodoErrorKind.Validation, "CLIENT_AUTH_INVALID", "此 Client 以 Cloudflare 登入，沒有 token 可重設。");
            var expiresAt = ClientRules.CheckExpiry(command.ExpiresAt, now);
            token = ClientToken.New();
            client.ReplaceToken(ClientToken.Hash(token), now, expiresAt);
            return Task.FromResult((client, (string?)null));
        }, ct);
        return result with { Token = token };
    }

    // 刪除 Client。待辦歷程與管理紀錄保留當時的名稱。
    public Task<ClientResult> DeleteAsync(int id, ConfirmClient command, CancellationToken ct) =>
        WriteAsync(AuditAction.DeleteClient, command.RequestId, id, new { command.ExpectedVersion }, (session, clients, _) =>
        {
            var client = Find(clients, id, command.ExpectedVersion);
            session.Remove(client);
            return Task.FromResult((client, (string?)null));
        }, ct);

    // 管理異動的共同流程。規則不符時交易已回滾，另外記錄錯誤代碼供追查，再由外層回應。
    async Task<ClientResult> WriteAsync(AuditAction action, string? requestId, int? id, object content,
        Func<IClientSession, IReadOnlyList<Client>, DateTime, Task<(Client Client, string? Detail)>> apply, CancellationToken ct)
    {
        try
        {
            return await store.WriteOnceAsync(clock, requestId, action.ToString(), id, content, async (session, now) =>
            {
                var (client, detail) = await apply(session, await session.ListAsync(ct), now);
                return (new ClientResult(ClientView.From(client)),
                    new AuditEntry { OccurredAtUtc = now, Action = action, Target = client.Name, Detail = detail });
            }, ct);
        }
        catch (TodoException error)
        {
            var target = (await store.ListAsync(CancellationToken.None)).FirstOrDefault(c => c.Id == id)?.Name;
            await RecordAsync(action, target, error.Code);
            throw;
        }
    }

    // 取得要異動的 Client 並比對版本。
    static Client Find(IReadOnlyList<Client> clients, int id, int? expectedVersion)
    {
        if (expectedVersion is null)
            throw TodoException.Invalid("缺少 expectedVersion。");
        var client = clients.FirstOrDefault(c => c.Id == id)
            ?? throw new TodoException(TodoErrorKind.NotFound, "CLIENT_NOT_FOUND", $"找不到編號 {id} 的 Client。");
        return client.Version == expectedVersion
            ? client
            : throw new TodoException(TodoErrorKind.Conflict, "VERSION_CONFLICT", "此 Client 已被其他操作修改，請重新讀取後再試。");
    }

    // 紀錄中的權限名稱。
    static string Label(ClientAccess access) => access == ClientAccess.ReadWrite ? "讀寫" : "唯讀";
}
