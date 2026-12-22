using Ctrack.Core;
using Npgsql;

namespace Ctrack.Admin;

public sealed record UserRow(Guid Id, string Email, string Name, string Status, DateTime CreatedAt, DateTime? LastSeenAt, string Providers);
public sealed record CountRow(string Key, long Count);
public sealed record CurrencyRow(string Code, string Name);
/// <summary>What users start with; each user can choose otherwise. Visibility: by_account, account or amount_only. Locale: "browser" or like sl-SI.</summary>
public sealed record SystemSettings(string DefaultCurrency, string DefaultVisibility, bool LedgerShowsAll, string Locale);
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

    public async Task<List<CurrencyRow>> CurrenciesAsync()
    {
        await using var cmd = data.CreateCommand("select code::text, name from app.currencies where active order by code");
        await using var r = await cmd.ExecuteReaderAsync();
        var list = new List<CurrencyRow>();
        while (await r.ReadAsync()) list.Add(new CurrencyRow(r.GetString(0), r.GetString(1)));
        return list;
    }

    public async Task<SystemSettings> SettingsAsync()
    {
        await using var cmd = data.CreateCommand("select default_currency::text, default_visibility, ledger_shows_all, locale from app.system_settings");
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return new SystemSettings(r.GetString(0), r.GetString(1), r.GetBoolean(2), r.GetString(3));
    }

    /// <summary>Saves the system defaults. The database refuses unknown currencies, visibilities and formats.</summary>
    public async Task SaveSettingsAsync(SystemSettings s, string adminName)
    {
        await using var conn = await data.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand("""
            update app.system_settings set default_currency = @c, default_visibility = @v, ledger_shows_all = @a, locale = @l, updated_at = now()
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("c", s.DefaultCurrency);
            cmd.Parameters.AddWithValue("v", s.DefaultVisibility);
            cmd.Parameters.AddWithValue("a", s.LedgerShowsAll);
            cmd.Parameters.AddWithValue("l", s.Locale);
            await cmd.ExecuteNonQueryAsync();
        }
        await Audit.WriteAsync(conn, tx, "admin", adminName, "system.settings", null, s);
        await tx.CommitAsync();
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
