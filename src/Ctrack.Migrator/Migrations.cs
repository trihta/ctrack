using Npgsql;

namespace Ctrack.Migrator;

/// <summary>
/// Applies db/migrations/*.sql in file-name order, each in its own transaction, and records
/// what ran in public.schema_migrations. Migrations are never edited after they ship: add a new file.
/// </summary>
public static class Migrations
{
    public static async Task<IReadOnlyList<string>> ApplyAsync(
        string connectionString, string directory, TextWriter? log = null, CancellationToken ct = default)
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var conn = await dataSource.OpenConnectionAsync(ct);

        await using (var create = new NpgsqlCommand(
            "create table if not exists public.schema_migrations (name text primary key, applied_at timestamptz not null default now())", conn))
            await create.ExecuteNonQueryAsync(ct);

        var done = new HashSet<string>(StringComparer.Ordinal);
        await using (var list = new NpgsqlCommand("select name from public.schema_migrations", conn))
        await using (var r = await list.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) done.Add(r.GetString(0));

        var applied = new List<string>();
        var files = Directory.GetFiles(directory, "*.sql").OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal);
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (done.Contains(name)) continue;

            var sql = await File.ReadAllTextAsync(file, ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            await using (var run = new NpgsqlCommand(sql, conn, tx))
                await run.ExecuteNonQueryAsync(ct);
            await using (var record = new NpgsqlCommand("insert into public.schema_migrations (name) values (@n)", conn, tx))
            {
                record.Parameters.AddWithValue("n", name);
                await record.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);

            log?.WriteLine($"applied {name}");
            applied.Add(name);
        }

        if (applied.Count == 0) log?.WriteLine("database is up to date");
        return applied;
    }
}
