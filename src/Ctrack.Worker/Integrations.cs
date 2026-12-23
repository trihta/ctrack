using System.Security.Cryptography;
using System.Text.Json;
using Ctrack.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Ctrack.Worker;

/// <summary>A transaction as a provider reports it, before it becomes a ledger entry.</summary>
public sealed record StagedTransaction(string ExternalId, DateOnly OccurredOn, long AmountMinor, string Kind, string Currency, string? Payee, string? Note);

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

            var posted = 0;
            foreach (var (stagingId, accountId, t) in rows)
            {
                await using var insert = new NpgsqlCommand("""
                    insert into app.entries (account_id, created_by, kind, occurred_on, amount_minor, currency, visibility, source, source_ref)
                    select @a, @me, @kind, @on, @amount, @cur, a.default_visibility, 'bank', @ref
                    from app.accounts a where a.id = @a and a.currency = @cur
                    on conflict (account_id, source, source_ref) where source_ref is not null do nothing
                    returning id
                    """, conn, tx);
                insert.Parameters.AddWithValue("a", accountId);
                insert.Parameters.AddWithValue("me", userId);
                insert.Parameters.AddWithValue("kind", t.Kind);
                insert.Parameters.AddWithValue("on", t.OccurredOn);
                insert.Parameters.AddWithValue("amount", t.AmountMinor);
                insert.Parameters.AddWithValue("cur", t.Currency);
                insert.Parameters.AddWithValue("ref", t.ExternalId);
                var entryId = await insert.ExecuteScalarAsync(ct) as Guid?;

                if (entryId is { } id)
                {
                    await using var details = new NpgsqlCommand(
                        "insert into app.entry_details (entry_id, payee_text, note) values (@id, @payee, @note)", conn, tx);
                    details.Parameters.AddWithValue("id", id);
                    details.Parameters.Add(new NpgsqlParameter("payee", NpgsqlDbType.Text) { Value = (object?)Cut(t.Payee, 300) ?? DBNull.Value });
                    details.Parameters.Add(new NpgsqlParameter("note", NpgsqlDbType.Text) { Value = (object?)Cut(t.Note, 10_000) ?? DBNull.Value });
                    await details.ExecuteNonQueryAsync(ct);

                    // Attach to an item when the payee has a default one (e.g. electricity -> Apartment).
                    await using var link = new NpgsqlCommand("select app.auto_link_entry(@id)", conn, tx);
                    link.Parameters.AddWithValue("id", id);
                    await link.ExecuteScalarAsync(ct);
                    posted++;
                }

                // In another currency than the account: adding it up would make the balance wrong, so it isn't posted.
                var foreign = false;
                if (entryId is null)
                {
                    await using var other = new NpgsqlCommand("select currency <> @cur from app.accounts where id = @a", conn, tx);
                    other.Parameters.AddWithValue("a", accountId);
                    other.Parameters.AddWithValue("cur", t.Currency);
                    foreign = await other.ExecuteScalarAsync(ct) is true;
                }

                await using var mark = new NpgsqlCommand(
                    "update app.import_staging set status = @s, entry_id = @e where id = @id", conn, tx);
                mark.Parameters.AddWithValue("s", entryId is not null ? "posted" : foreign ? "error" : "duplicate");
                mark.Parameters.Add(new NpgsqlParameter("e", NpgsqlDbType.Uuid) { Value = (object?)entryId ?? DBNull.Value });
                mark.Parameters.AddWithValue("id", stagingId);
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
