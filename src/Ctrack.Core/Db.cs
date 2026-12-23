using Npgsql;

namespace Ctrack.Core;

/// <summary>
/// Runs database work as a specific ctrack user. Every call opens a transaction and sets
/// <c>app.user_id</c> for it, so PostgreSQL row-level security decides what the user may see.
/// </summary>
public sealed class Db(NpgsqlDataSource dataSource)
{
    private static readonly AsyncLocal<string?> Zone = new();

    /// <summary>
    /// The time zone of the person the current request is from, already checked to be one PostgreSQL knows. It becomes the transaction's
    /// time zone, so current_date is their day. Null: the database's own, UTC.
    /// </summary>
    public static string? TimeZone { get => Zone.Value; set => Zone.Value = value; }

    public async Task<T> AsUserAsync<T>(
        Guid userId,
        Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work,
        CancellationToken ct = default,
        System.Data.IsolationLevel isolation = System.Data.IsolationLevel.ReadCommitted)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(isolation, ct);
        await using (var set = new NpgsqlCommand("select set_config('app.user_id', @u, true), set_config('TimeZone', coalesce(@z, current_setting('TimeZone')), true)", conn, tx))
        {
            set.Parameters.AddWithValue("u", userId.ToString());
            set.Parameters.Add(new NpgsqlParameter("z", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)TimeZone ?? DBNull.Value });
            await set.ExecuteNonQueryAsync(ct);
        }

        var result = await work(conn, tx);
        await tx.CommitAsync(ct);
        return result;
    }

    /// <summary>Work that is not tied to a user (sign-in, job queue). Row-level security still applies to the role.</summary>
    public async Task<T> AsServiceAsync<T>(Func<NpgsqlConnection, Task<T>> work, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await work(conn);
    }
}
