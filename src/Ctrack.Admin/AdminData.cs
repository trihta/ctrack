using Ctrack.Core;
using Npgsql;

namespace Ctrack.Admin;

public sealed record UserRow(Guid Id, string Email, string Name, string Status, DateTime CreatedAt, DateTime? LastSeenAt, string Providers);
public sealed record CountRow(string Key, long Count);
public sealed record IntegrationRow(string Provider, string Status, long Connections, DateTime? LastSync, string? LastError);

/// <summary>
/// Reads the user database as the ctrack_admin role. That role has column grants on the user
/// directory, job status and integration health only; any query touching accounts or entries fails.
/// </summary>
public sealed class AdminData(NpgsqlDataSource data)
{
    public async Task<bool> DatabaseOkAsync()
    {
        try
        {
            await using var cmd = data.CreateCommand("select 1");
            await cmd.ExecuteScalarAsync();
            return true;
        }
        catch (NpgsqlException)
        {
            return false;
        }
    }

    public async Task<List<UserRow>> UsersAsync()
    {
        await using var cmd = data.CreateCommand("""
            select u.id, u.email, u.display_name, u.status, u.created_at, u.last_seen_at,
                   coalesce((select string_agg(distinct i.provider, ', ') from app.user_identities i where i.user_id = u.id), '')
            from app.users u order by u.created_at
            """);
        await using var r = await cmd.ExecuteReaderAsync();
        var list = new List<UserRow>();
        while (await r.ReadAsync())
            list.Add(new UserRow(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetDateTime(4), r.IsDBNull(5) ? null : r.GetDateTime(5), r.GetString(6)));
        return list;
    }

    public async Task<List<CountRow>> JobCountsAsync()
    {
        await using var cmd = data.CreateCommand("select status, count(*) from app.jobs group by status order by status");
        await using var r = await cmd.ExecuteReaderAsync();
        var list = new List<CountRow>();
        while (await r.ReadAsync()) list.Add(new CountRow(r.GetString(0), r.GetInt64(1)));
        return list;
    }

    public async Task<List<IntegrationRow>> IntegrationsAsync()
    {
        await using var cmd = data.CreateCommand("""
            select provider, status, count(*), max(last_sync_at), max(last_error)
            from app.integration_connections group by provider, status order by provider, status
            """);
        await using var r = await cmd.ExecuteReaderAsync();
        var list = new List<IntegrationRow>();
        while (await r.ReadAsync())
            list.Add(new IntegrationRow(r.GetString(0), r.GetString(1), r.GetInt64(2),
                r.IsDBNull(3) ? null : r.GetDateTime(3), r.IsDBNull(4) ? null : r.GetString(4)));
        return list;
    }

    public async Task SetUserStatusAsync(Guid userId, string status, string adminName)
    {
        if (status is not ("active" or "disabled")) throw new ArgumentOutOfRangeException(nameof(status));
        await using var conn = await data.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand("update app.users set status = @s where id = @id", conn, tx))
        {
            cmd.Parameters.AddWithValue("s", status);
            cmd.Parameters.AddWithValue("id", userId);
            await cmd.ExecuteNonQueryAsync();
        }
        await Audit.WriteAsync(conn, tx, "admin", adminName, "user.status", userId.ToString(), new { status });
        await tx.CommitAsync();
    }
}
