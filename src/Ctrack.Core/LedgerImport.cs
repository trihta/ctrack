using System.Text.Json;
using Ctrack.Core.Import;
using Npgsql;
using NpgsqlTypes;

namespace Ctrack.Core;

/// <summary>A row the way it is to be saved, seen from the account: money that left is negative.</summary>
/// <param name="Action">new, link (its entry is there and only gets the reference) or join (its entry is the other half of a transfer).</param>
/// <param name="Other">The other account of a transfer.</param>
public sealed record ImportRow(int N, Guid Account, string? Ref, DateOnly On, long Minor, string Action, Guid? Entry = null, Guid? Other = null, long? Arrived = null,
    string? Payee = null, string? Note = null, Guid? Category = null, bool Refund = false, string[]? Tags = null);

/// <summary>
/// From statement lines to the ledger, as the user whose transaction it is: finds what is there already and saves the rest. Used by the files
/// people import and by the worker for bank connections, so that both know the same lines.
/// </summary>
public static class LedgerImport
{
    private static readonly JsonSerializerOptions Camel = new(JsonSerializerDefaults.Web);

    public static async Task<List<Found>> MatchAsync(NpgsqlConnection conn, NpgsqlTransaction tx, IReadOnlyList<MatchRow> rows, CancellationToken ct = default, IReadOnlySet<Guid>? takenBefore = null)
    {
        if (rows.Count == 0) return [];
        var accounts = rows.Select(r => r.Account).Distinct().ToArray();
        var (from, to) = (rows.Min(r => r.On).AddDays(-BankMatch.Days), rows.Max(r => r.On).AddDays(BankMatch.Days));

        var known = new List<KnownRef>();
        await using (var cmd = new NpgsqlCommand("select r_account, r_ref, r_entry from app.bank_refs_known(@accounts, @refs, @from, @to)", conn, tx) { CommandTimeout = 120 })
        {
            Days(cmd, accounts, from, to);
            cmd.Parameters.Add(new NpgsqlParameter("refs", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = rows.Select(r => r.Ref).ToArray() });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) known.Add(new(r.GetGuid(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetGuid(2)));
        }

        var candidates = new List<Candidate>();
        await using (var cmd = new NpgsqlCommand("select r_entry, r_account, r_on, r_minor, r_name, r_kind, r_mine from app.import_candidates(@accounts, @from, @to)", conn, tx) { CommandTimeout = 120 })
        {
            Days(cmd, accounts, from, to);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                candidates.Add(new(r.GetGuid(0), r.GetGuid(1), r.GetFieldValue<DateOnly>(2), r.GetInt64(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.GetBoolean(6)));
        }
        return BankMatch.Find(rows, known, candidates, await IbansAsync(conn, tx, ct), takenBefore);
    }

    private static void Days(NpgsqlCommand cmd, Guid[] accounts, DateOnly from, DateOnly to)
    {
        cmd.Parameters.Add(new NpgsqlParameter("accounts", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = accounts });
        cmd.Parameters.Add(new NpgsqlParameter("from", NpgsqlDbType.Date) { Value = from });
        cmd.Parameters.Add(new NpgsqlParameter("to", NpgsqlDbType.Date) { Value = to });
    }

    /// <summary>The numbers of the person's own accounts, as told by the statements they have imported.</summary>
    public static async Task<Dictionary<string, Guid>> IbansAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct = default)
    {
        var ibans = new Dictionary<string, Guid>();
        await using var cmd = new NpgsqlCommand("select m.key, a.id from app.import_memory m join app.accounts a on a.id = (m.value ->> 'account')::uuid where m.kind = 'iban' and app.member_role(a.id) in ('owner', 'manager', 'contributor')", conn, tx);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) ibans[r.GetString(0)] = r.GetGuid(1);
        return ibans;
    }

    /// <summary>All of them or none. Returns the import, which can be undone.</summary>
    public static async Task<Guid> SaveAsync(NpgsqlConnection conn, NpgsqlTransaction tx, IEnumerable<ImportRow> rows, string format, string? visibility, Guid? account, CancellationToken ct = default)
    {
        await using var cmd = new NpgsqlCommand("select app.import_entries(@rows, @format, @visibility, @account)", conn, tx) { CommandTimeout = 300 };
        cmd.Parameters.Add(new NpgsqlParameter("rows", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(rows, Camel) });
        cmd.Parameters.Add(new NpgsqlParameter("format", NpgsqlDbType.Text) { Value = format });
        cmd.Parameters.Add(new NpgsqlParameter("visibility", NpgsqlDbType.Text) { Value = (object?)visibility ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("account", NpgsqlDbType.Uuid) { Value = (object?)account ?? DBNull.Value });
        return (Guid)(await cmd.ExecuteScalarAsync(ct))!;
    }
}
