using System.Security.Cryptography;
using System.Text.Json;
using Ctrack.Core;
using Ctrack.Core.Import;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Ctrack.Worker;

/// <summary>A transaction as a provider reports it, before it becomes a ledger entry.</summary>
public sealed record StagedTransaction(string ExternalId, DateOnly OccurredOn, long AmountMinor, string Kind, string Currency, string? Payee, string? Note, string? Iban = null);

public sealed record IntegrationContext(Guid ConnectionId, Guid UserId, Guid AccountId, byte[]? Credentials, DateTimeOffset? LastSyncAt);

/// <param name="Balance">What the bank has booked, if the provider knows it.</param>
/// <param name="ValidUntil">When the person has to allow it again.</param>
public sealed record FetchResult(IReadOnlyList<StagedTransaction> Transactions, byte[]? UpdatedCredentials = null, FetchedBalance? Balance = null, DateTimeOffset? ValidUntil = null);
/// <param name="On">The last day whose payments are in it.</param>
public sealed record FetchedBalance(long Minor, string Currency, DateOnly On);

/// <summary>Something the job can't repair by trying again at once: a bank that is busy, or an access that ended. The reason is a fixed word, for the person and the console.</summary>
public sealed class ProviderException(string reason) : Exception(reason);

/// <summary>
/// One implementation per provider (a PSD2 bank aggregator, receipt OCR, CSV import...).
/// A provider only fetches and normalises; staging, de-duplication and posting are shared.
/// </summary>
public interface IIntegrationProvider
{
    string Id { get; }
    Task<FetchResult> FetchAsync(IntegrationContext context, CancellationToken ct);
}

/// <summary>Encrypts provider credentials at rest with a key that only the worker has (AES-256-GCM).</summary>
public sealed class CredentialProtector(IConfiguration config)
{
    private byte[] Key => Convert.FromBase64String(config["Worker:CredentialKey"]
        ?? throw new InvalidOperationException("Worker:CredentialKey is not set (32 random bytes, base64)"));

    public byte[] Protect(byte[] plain)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(Key, 16);
        aes.Encrypt(nonce, plain, cipher, tag);
        return [.. nonce, .. tag, .. cipher];
    }

    public byte[] Unprotect(byte[] sealedData)
    {
        var nonce = sealedData.AsSpan(0, 12);
        var tag = sealedData.AsSpan(12, 16);
        var cipher = sealedData.AsSpan(28);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(Key, 16);
        aes.Decrypt(nonce, cipher, tag, plain);
        return plain;
    }
}

/// <summary>
/// Job "integration.sync" with payload {"connectionId": "..."}:
/// fetch from the provider, stage rows, then post them to the ledger acting as the connection's user,
/// so row-level security applies exactly as if they had typed the entries themselves.
/// </summary>
public sealed class IntegrationSyncJob(
    NpgsqlDataSource data, Db db, IEnumerable<IIntegrationProvider> providers, CredentialProtector protector,
    ILogger<IntegrationSyncJob> log) : IJobHandler
{
    private readonly Dictionary<string, IIntegrationProvider> _providers = providers.ToDictionary(p => p.Id);

    public string Kind => "integration.sync";

    public async Task HandleAsync(JsonElement payload, CancellationToken ct)
    {
        var connectionId = payload.GetProperty("connectionId").GetGuid();

        Guid userId, accountId;
        string providerId;
        byte[]? sealedCredentials;
        DateTimeOffset? lastSync;
        await using (var cmd = data.CreateCommand("""
            select user_id, account_id, provider, enc_credentials, last_sync_at
            from app.integration_connections where id = @id and status in ('active', 'pending')
            """))
        {
            cmd.Parameters.AddWithValue("id", connectionId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) { log.LogInformation("Connection {Id} is not active; skipping", connectionId); return; }
            if (r.IsDBNull(1)) throw new InvalidOperationException("Connection has no target account");
            userId = r.GetGuid(0);
            accountId = r.GetGuid(1);
            providerId = r.GetString(2);
            sealedCredentials = r.IsDBNull(3) ? null : r.GetFieldValue<byte[]>(3);
            lastSync = r.IsDBNull(4) ? null : r.GetFieldValue<DateTimeOffset>(4);
        }

        if (!_providers.TryGetValue(providerId, out var provider))
            throw new InvalidOperationException($"Provider '{providerId}' is not installed");

        var credentials = sealedCredentials is null ? null : protector.Unprotect(sealedCredentials);
        FetchResult result;
        try
        {
            result = await provider.FetchAsync(new IntegrationContext(connectionId, userId, accountId, credentials, lastSync), ct);
        }
        catch (ProviderException ex)
        {
            // Not thrown on: the queue would try five times within an hour, and a bank answers about four times a day.
            await WaitAsync(connectionId, ex.Message, ct);
            log.LogInformation("Connection {Id}: {Reason}", connectionId, ex.Message);
            return;
        }
        catch (Exception ex)
        {
            await SetConnectionAsync(connectionId, "error", ex.Message, null, ct);
            throw;
        }

        foreach (var t in result.Transactions)
        {
            await using var stage = data.CreateCommand("""
                insert into app.import_staging (connection_id, account_id, external_id, payload)
                values (@c, @a, @x, @p::jsonb)
                on conflict (connection_id, external_id) do nothing
                """);
            stage.Parameters.AddWithValue("c", connectionId);
            stage.Parameters.AddWithValue("a", accountId);
            stage.Parameters.AddWithValue("x", t.ExternalId);
            stage.Parameters.AddWithValue("p", JsonSerializer.Serialize(t));
            await stage.ExecuteNonQueryAsync(ct);
        }

        var posted = await PostStagedAsync(connectionId, userId, ct);
        await SetConnectionAsync(connectionId, "active", null,
            result.UpdatedCredentials is null ? null : protector.Protect(result.UpdatedCredentials), ct);
        await SaveBalanceAsync(connectionId, userId, accountId, result, ct);
        log.LogInformation("Connection {Id}: {Fetched} fetched, {Posted} posted", connectionId, result.Transactions.Count, posted);
    }

    private Task<int> PostStagedAsync(Guid connectionId, Guid userId, CancellationToken ct) =>
        db.AsUserAsync(userId, async (conn, tx) =>
        {
            var rows = new List<(long Id, Guid AccountId, StagedTransaction T)>();
            await using (var select = new NpgsqlCommand(
                "select id, account_id, payload::text from app.import_staging where connection_id = @c and status = 'new' order by id", conn, tx))
            {
                select.Parameters.AddWithValue("c", connectionId);
                await using var r = await select.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                    rows.Add((r.GetInt64(0), r.GetGuid(1), JsonSerializer.Deserialize<StagedTransaction>(r.GetString(2))!));
            }

            // In another currency than the account: adding it up would make the balance wrong, so it isn't posted.
            var currencies = new Dictionary<Guid, string>();
            foreach (var account in rows.Select(r => r.AccountId).Distinct())
            {
                await using var currency = new NpgsqlCommand("select currency::text from app.accounts where id = @a", conn, tx);
                currency.Parameters.AddWithValue("a", account);
                if (await currency.ExecuteScalarAsync(ct) is string code) currencies[account] = code;
            }
            var own = rows.Where(r => currencies.GetValueOrDefault(r.AccountId) == r.T.Currency && r.T.AmountMinor > 0).ToDictionary(r => (int)(r.Id % int.MaxValue));
            long Signed(StagedTransaction t) => t.Kind == "expense" ? -t.AmountMinor : t.AmountMinor;

            // The same as for a file somebody imports; without anyone to ask, only what is sure is linked to an entry that is there.
            var before = new HashSet<Guid>();
            await using (var earlier = new NpgsqlCommand("select entry_id from app.import_staging where connection_id = @c and entry_id is not null", conn, tx))
            {
                earlier.Parameters.AddWithValue("c", connectionId);
                await using var r = await earlier.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) before.Add(r.GetGuid(0));
            }
            var found = await LedgerImport.MatchAsync(conn, tx, [.. own.Select(r => new MatchRow(r.Key, r.Value.AccountId, r.Value.T.ExternalId, r.Value.T.OccurredOn, Signed(r.Value.T), r.Value.T.Payee, BankFile.Iban(r.Value.T.Iban)))], ct, before);
            // What could be meant in two ways waits for the person (SourceEndpoints): entered at once, it could stand there twice, or not at all.
            var ask = found.Where(f => f is { Status: "same" } and not { Clear: true, Sure: true } or { Status: "other-side", Clear: false }).ToDictionary(f => f.N);
            var status = found.ToDictionary(f => f.N, f => f switch
            {
                { Status: "there" } or { Status: "same", Clear: true, Sure: true } => "duplicate",
                { Status: "deleted" } => "ignored",
                { Status: "same" or "other-side" } when ask.ContainsKey(f.N) => "ask",
                _ => "posted",
            });
            var save = found.Where(f => f.Status is not ("there" or "deleted") && !ask.ContainsKey(f.N)).Select(f =>
            {
                var (_, account, t) = own[f.N];
                var action = f is { Status: "same", Clear: true, Sure: true } ? "link" : f is { Status: "other-side", Clear: true } ? "join" : "new";
                return new ImportRow(f.N, account, t.ExternalId, t.OccurredOn, Signed(t), action, action == "new" ? null : f.Entry, null, null, Cut(t.Payee, 300), Cut(t.Note, 10_000));
            }).ToList();
            if (save.Count > 0) await LedgerImport.SaveAsync(conn, tx, save, "Bank connection", null, rows[0].AccountId, ct);
            var posted = status.Values.Count(s => s == "posted");

            foreach (var (id, _, line) in rows)
            {
                var n = (int)(id % int.MaxValue);
                var (state, reason) = ask.TryGetValue(n, out var a) ? ("ask", a.Status == "same" ? "same" : "transfer") : own.ContainsKey(n) ? (status[n], (string?)null) : line.AmountMinor > 0 ? ("ask", "currency") : ("error", null);
                await using var mark = new NpgsqlCommand("""
                    update app.import_staging s set status = @s, reason = @r, suggested = @e, payload = case when @s = 'ask' then payload end, entry_id = case when @s = 'ask' then null else (select b.r_entry from app.bank_refs_known(array[s.account_id], array[s.external_id], 'infinity', '-infinity') b) end where id = @id
                    """, conn, tx);
                mark.Parameters.AddWithValue("s", state);
                mark.Parameters.Add(new NpgsqlParameter("r", NpgsqlDbType.Text) { Value = (object?)reason ?? DBNull.Value });
                mark.Parameters.Add(new NpgsqlParameter("e", NpgsqlDbType.Uuid) { Value = (object?)a?.Entry ?? DBNull.Value });
                mark.Parameters.AddWithValue("id", id);
                await mark.ExecuteNonQueryAsync(ct);
            }

            await Audit.WriteAsync(conn, tx, "system", "worker", "integration.posted", connectionId.ToString(), new { posted }, ct);
            return posted;
        }, ct);

    /// <summary>An access that ended waits for the person; anything else is tried again later, by itself.</summary>
    private async Task WaitAsync(Guid id, string reason, CancellationToken ct)
    {
        await using var cmd = data.CreateCommand("""
            update app.integration_connections set last_error = @e, status = case when @ended then 'expired' else 'active' end,
              next_sync_at = case when @ended then null else now() + case when @e = 'busy' then interval '6 hours' when @e = 'away' then interval '1 hour' when last_sync_at is null then interval '15 minutes' else interval '3 hours' end end
            where id = @id
            """);
        cmd.Parameters.AddWithValue("e", reason);
        cmd.Parameters.AddWithValue("ended", reason is "expired" or "gone");
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task SaveBalanceAsync(Guid id, Guid userId, Guid accountId, FetchResult result, CancellationToken ct)
    {
        if (result.Balance is null && result.ValidUntil is null) return;
        await db.AsUserAsync(userId, async (conn, tx) =>
        {
            await using var cmd = new NpgsqlCommand("""
                update app.integration_connections c set consent_expires_at = coalesce(@until, consent_expires_at),
                  source_balance_minor = case when a.currency = @currency then @minor else c.source_balance_minor end, source_balance_at = case when a.currency = @currency then now() else c.source_balance_at end, source_balance_on = case when a.currency = @currency then @on else c.source_balance_on end
                from app.accounts a where c.id = @id and a.id = @account and c.account_id = a.id
                """, conn, tx);
            cmd.Parameters.Add(new NpgsqlParameter("until", NpgsqlDbType.TimestampTz) { Value = (object?)result.ValidUntil?.ToUniversalTime() ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("currency", NpgsqlDbType.Text) { Value = (object?)result.Balance?.Currency ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("minor", NpgsqlDbType.Bigint) { Value = (object?)result.Balance?.Minor ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("on", NpgsqlDbType.Date) { Value = (object?)result.Balance?.On ?? DBNull.Value });
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("account", accountId);
            await cmd.ExecuteNonQueryAsync(ct);
            // Asked for when it was bound: once, after the first payments are in.
            await using var match = new NpgsqlCommand("select match_balance and source_balance_minor is not null and app.match_source_balance(id) from app.integration_connections where id = @id", conn, tx);
            match.Parameters.AddWithValue("id", id);
            if (await match.ExecuteScalarAsync(ct) is true)
            {
                await using var done = new NpgsqlCommand("update app.integration_connections set match_balance = false where id = @id", conn, tx);
                done.Parameters.AddWithValue("id", id);
                await done.ExecuteNonQueryAsync(ct);
            }
            return true;
        }, ct);
    }

    /// <summary>As much as the database takes: a bank's long text must not stop the import.</summary>
    private static string? Cut(string? text, int most) => text is { } t && t.Length > most ? t[..most] : text;

    private async Task SetConnectionAsync(Guid id, string status, string? error, byte[]? newCredentials, CancellationToken ct)
    {
        await using var cmd = data.CreateCommand("""
            update app.integration_connections
            set status = @s, last_error = @e,
                last_sync_at = case when @s = 'active' then now() else last_sync_at end,
                enc_credentials = coalesce(@c, enc_credentials)
            where id = @id
            """);
        cmd.Parameters.AddWithValue("s", status);
        cmd.Parameters.Add(new NpgsqlParameter("e", NpgsqlDbType.Text) { Value = (object?)error ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("c", NpgsqlDbType.Bytea) { Value = (object?)newCredentials ?? DBNull.Value });
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
