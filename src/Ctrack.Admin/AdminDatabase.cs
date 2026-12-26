using Ctrack.Core;
using Npgsql;

namespace Ctrack.Admin;

public sealed record DatabaseSize(string Version, long Bytes, DateTimeOffset Started);
/// <param name="Rows">PostgreSQL's estimate; null when it has never counted.</param>
public sealed record TableRow(string Name, long? Rows, long Bytes, long IndexBytes, long DeadRows, DateTime? Vacuumed, DateTime? Analyzed);
/// <param name="State">Null when the database doesn't let us see it.</param>
/// <param name="Started">Together with the number it says which query it is, so that stopping can't hit the next one.</param>
public sealed record ActivityRow(int Pid, string Role, string? State, long? Started, int? Seconds, string? Wait, int[] BlockedBy, string? Query, bool CanCancel);
/// <summary>A technical table that can be looked at. <paramref name="Columns"/>: the heading and the SQL for it, which gives text.</summary>
public sealed record TechnicalTable(string Id, string Name, string What, string From, string Order, IReadOnlyList<(string Heading, string Sql)> Columns);
public sealed record TablePage(IReadOnlyList<string?[]> Rows, bool More);

/// <summary>
/// The Database page: sizes, what is running, and a few technical tables. Read as ctrack_admin like everything else, which has
/// no grant on anything of the users'; what others are running comes from functions that leave out every value (0025).
/// </summary>
public sealed partial class AdminData
{
    public const int PageSize = 50;

    private static string Time(string column) => $"to_char({column} at time zone 'UTC', 'YYYY-MM-DD HH24:MI:SS')";
    private static string Text(string column) => $"{column}::text";
    private static string YesNo(string column) => $"case when {column} then 'yes' when not {column} then 'no' end";

    /// <summary>
    /// The only tables whose contents the console shows, and the only columns. Nothing here is about a person or money. Left out on
    /// purpose: a job's payload and last error, which can name a record or quote a value, and the checksum of a backup.
    /// </summary>
    public static readonly IReadOnlyList<TechnicalTable> TechnicalTables =
    [
        new("migrations", "Applied migrations", "Changes to the database's structure, one per file.", "public.schema_migrations", "applied_at desc, name desc",
            [("File", "name"), ("Applied (UTC)", Time("applied_at"))]),
        new("jobs", "Background jobs", "Completed and pending jobs of the worker.", "app.jobs", "jobs.id desc",
            [("Number", Text("id")), ("Kind", "kind"), ("Status", "status"), ("Runs at (UTC)", Time("run_at")), ("Attempts", "attempts || ' of ' || max_attempts"), ("Created (UTC)", Time("created_at")), ("Finished (UTC)", Time("finished_at"))]),
        new("backups", "Server backups", "Encrypted backups created by the server.", "app.system_backups", "requested_at desc",
            [("Requested (UTC)", Time("requested_at")), ("Ready (UTC)", Time("created_at")), ("Finished (UTC)", Time("finished_at")), ("Bytes", Text("bytes")), ("With documents", YesNo("with_files")), ("Missing documents", Text("missing_files")), ("Error", "error")]),
        new("settings", "System defaults", "Default settings for new users.", "app.system_settings", "only_row",
            [("Currency", Text("default_currency")), ("Visibility", "default_visibility"), ("Ledger shows all accounts", YesNo("ledger_shows_all")), ("Format", "locale"), ("Changed (UTC)", Time("updated_at"))]),
        new("currencies", "Currencies", "Currencies supported by Talerino.", "app.currencies", "code",
            [("Code", Text("code")), ("Name", "name"), ("Type", "type"), ("Decimals", Text("decimals")), ("In use", YesNo("active"))]),
        new("rates", "Exchange rates", "Reference rates for one euro: from the European Central Bank, and from Frankfurter for currencies that it does not publish.", "app.exchange_rates", "on_date desc, currency",
            [("Day", Text("on_date")), ("Currency", Text("currency")), ("Per euro", Text("per_euro")), ("Source", "source")]),
    ];

    /// <summary>Runs one query that must not wait for long: this page is for when something else is stuck.</summary>
    private async Task<List<T>> LookAsync<T>(string sql, Func<NpgsqlDataReader, T> row, Action<NpgsqlCommand>? fill = null, CancellationToken ct = default)
    {
        await using var conn = await data.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var limits = new NpgsqlCommand("set transaction read only; set local lock_timeout = '2s'; set local statement_timeout = '8s'", conn, tx))
            await limits.ExecuteNonQueryAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        fill?.Invoke(cmd);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<T>();
        while (await r.ReadAsync(ct)) list.Add(row(r));
        return list;
    }

    public async Task<DatabaseSize> DatabaseSizeAsync(CancellationToken ct) => (await LookAsync(
        "select split_part(current_setting('server_version'), ' ', 1), pg_database_size(current_database()), pg_postmaster_start_time()",
        r => new DatabaseSize(r.GetString(0), r.GetInt64(1), r.GetFieldValue<DateTimeOffset>(2)), ct: ct))[0];

    public Task<List<TableRow>> TablesAsync(CancellationToken ct) => LookAsync("""
        select case n.nspname when 'app' then '' else n.nspname || '.' end || c.relname, case when c.reltuples >= 0 then c.reltuples::bigint end,
               coalesce(pg_table_size(c.oid), 0), coalesce(pg_indexes_size(c.oid), 0), coalesce(s.n_dead_tup, 0),
               greatest(s.last_vacuum, s.last_autovacuum), greatest(s.last_analyze, s.last_autoanalyze)
        from pg_class c join pg_namespace n on n.oid = c.relnamespace left join pg_stat_user_tables s on s.relid = c.oid
        where c.relkind = 'r' and n.nspname in ('app', 'public')
        order by coalesce(pg_total_relation_size(c.oid), 0) desc, 1
        """, r => new TableRow(r.GetString(0), r.IsDBNull(1) ? null : r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4),
            r.IsDBNull(5) ? null : r.GetDateTime(5), r.IsDBNull(6) ? null : r.GetDateTime(6)), ct: ct);

    /// <summary>Busy and waiting connections first.</summary>
    public Task<List<ActivityRow>> ActivityAsync(CancellationToken ct) => LookAsync("""
        select r_pid, r_role, r_state, r_started, r_seconds, r_wait, coalesce(r_blocked_by, '{}'), r_query, coalesce(r_can_cancel, false)
        from app.database_activity() order by cardinality(coalesce(r_blocked_by, '{}')) desc, r_state = 'active' desc nulls last, r_seconds desc nulls last, r_pid
        """, r => new ActivityRow(r.GetInt32(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetInt64(3), r.IsDBNull(4) ? null : r.GetInt32(4),
            r.IsDBNull(5) ? null : r.GetString(5), r.GetFieldValue<int[]>(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetBoolean(8)), ct: ct);

    /// <param name="page">From 1.</param>
    public async Task<TablePage> TechnicalTableAsync(TechnicalTable table, int page, CancellationToken ct)
    {
        // Every part of this comes from the list above, never from a request.
        var rows = await LookAsync($"select {string.Join(", ", table.Columns.Select(c => c.Sql))} from {table.From} order by {table.Order} limit @n offset @o",
            r => Enumerable.Range(0, table.Columns.Count).Select(i => r.IsDBNull(i) ? null : r.GetString(i)).ToArray(), cmd =>
            {
                cmd.Parameters.AddWithValue("n", PageSize + 1);
                cmd.Parameters.AddWithValue("o", (long)(page - 1) * PageSize);
            }, ct);
        return new TablePage([.. rows.Take(PageSize)], rows.Count > PageSize);
    }

    /// <summary>Stops one query of the app or the worker. False when it has ended meanwhile; then nothing is written either.</summary>
    public async Task<bool> CancelQueryAsync(int pid, long started, string adminName)
    {
        await using var conn = await data.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        // The line in the audit log first: if it can't be written, nothing is stopped.
        await Audit.WriteAsync(conn, tx, "admin", adminName, "database.cancel_query", pid.ToString());
        await using var cmd = new NpgsqlCommand("select app.cancel_query(@p, @s)", conn, tx);
        cmd.Parameters.AddWithValue("p", pid);
        cmd.Parameters.AddWithValue("s", started);
        if (await cmd.ExecuteScalarAsync() is not true) return false;
        await tx.CommitAsync();
        return true;
    }

    /// <summary>One line in the audit log, for what happens outside the database.</summary>
    public async Task AuditAsync(string action, string target, string adminName)
    {
        await using var conn = await data.OpenConnectionAsync();
        await Audit.WriteAsync(conn, null, "admin", adminName, action, target);
    }
}
