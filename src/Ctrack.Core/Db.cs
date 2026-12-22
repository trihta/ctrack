using Npgsql;

namespace Ctrack.Core;

/// <summary>
/// Runs database work as a specific ctrack user. Every call opens a transaction and sets
/// <c>app.user_id</c> for it, so PostgreSQL row-level security decides what the user may see.
/// </summary>
public sealed class Db(NpgsqlDataSource dataSource)
{
    public async Task<T> AsUserAsync<T>(
        Guid userId,
        Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work,
        CancellationToken ct = default,
        System.Data.IsolationLevel isolation = System.Data.IsolationLevel.ReadCommitted)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(isolation, ct);
        await using (var set = new NpgsqlCommand("select set_config('app.user_id', @u, true)", conn, tx))
        {
            set.Parameters.AddWithValue("u", userId.ToString());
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
