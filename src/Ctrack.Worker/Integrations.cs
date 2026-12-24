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

public sealed record FetchResult(IReadOnlyList<StagedTransaction> Transactions, byte[]? UpdatedCredentials = null);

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

            // The same as for a file somebody imports; without anyone to ask, only what is clear is linked to an entry that is there.
            var found = await LedgerImport.MatchAsync(conn, tx, [.. own.Select(r => new MatchRow(r.Key, r.Value.AccountId, r.Value.T.ExternalId, r.Value.T.OccurredOn, Signed(r.Value.T), r.Value.T.Payee, BankFile.Iban(r.Value.T.Iban)))], ct);
            var status = found.ToDictionary(f => f.N, f => f switch
            {
                { Status: "there" } or { Status: "same", Clear: true } => "duplicate",
                { Status: "deleted" } => "ignored",
                _ => "posted",
            });
            var save = found.Where(f => f.Status is not ("there" or "deleted")).Select(f =>
            {
                var (_, account, t) = own[f.N];
                var action = f is { Status: "same", Clear: true } ? "link" : f is { Status: "other-side", Clear: true } ? "join" : "new";
                return new ImportRow(f.N, account, t.ExternalId, t.OccurredOn, Signed(t), action, action == "new" ? null : f.Entry, null, null, Cut(t.Payee, 300), Cut(t.Note, 10_000));
            }).ToList();
            if (save.Count > 0) await LedgerImport.SaveAsync(conn, tx, save, "Bank connection", null, rows[0].AccountId, ct);
            var posted = status.Values.Count(s => s == "posted");

            foreach (var (id, _, _) in rows)
            {
                await using var mark = new NpgsqlCommand("""
                    update app.import_staging s set status = @s, entry_id = (select b.r_entry from app.bank_refs_known(array[s.account_id], array[s.external_id], 'infinity', '-infinity') b) where id = @id
                    """, conn, tx);
                mark.Parameters.AddWithValue("s", status.GetValueOrDefault((int)(id % int.MaxValue), "error"));
                mark.Parameters.AddWithValue("id", id);
                await mark.ExecuteNonQueryAsync(ct);
            }

            await Audit.WriteAsync(conn, tx, "system", "worker", "integration.posted", connectionId.ToString(), new { posted }, ct);
            return posted;
        }, ct);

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
