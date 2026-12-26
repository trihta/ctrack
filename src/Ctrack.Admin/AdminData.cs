using Ctrack.Core;
using Ctrack.Versions;
using Npgsql;

namespace Ctrack.Admin;

public sealed record UserRow(Guid Id, string Email, string Name, string Status, DateTime CreatedAt, DateTime? LastSeenAt, string Providers);
public sealed record CountRow(string Key, long Count);
public sealed record CurrencyRow(string Code, string Name);
/// <summary>What users start with; each user can choose otherwise. Visibility: by_account, account or amount_only. Locale: "browser" or like sl-SI.</summary>
public sealed record SystemSettings(string DefaultCurrency, string DefaultVisibility, bool LedgerShowsAll, string Locale, string Language = "en", bool LanguageForced = false);
/// <summary>A computer that fetches the server's encrypted backup. Problem: null when all is well.</summary>
public sealed record BackupAgentRow(Guid Id, string Name, string? Folder, string Every, string At, int KeepLast, int KeepMonths, bool Paused,
    DateTime? LastHeartbeatAt, DateTime? LastGoodAt, long? LastGoodBytes, string? Problem, string? Version);
/// <summary>How many computers run this build of a program. Version: null when it gave no version anyone could know.</summary>
public sealed record AgentBuildRow(string Agent, string? Version, long Computers);
/// <summary>Limits for documents, and how much is stored in all. Never whose or what.</summary>
public sealed record FileSettings(int MaxFileMb, int MaxPersonMb, bool AcceptedWithoutBackup, bool Open, long People, long Files, long Bytes);
public sealed record IntegrationRow(string Provider, string Status, long Connections, DateTime? LastSync, string? LastError);

/// <summary>
/// Reads the user database as the ctrack_admin role. That role has column grants on the user
/// directory, job status and integration health only; any query touching accounts or entries fails.
/// </summary>
public sealed partial class AdminData(NpgsqlDataSource data)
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

    /// <param name="page">From 1.</param>
    public async Task<(List<UserRow> Rows, long Total)> UsersAsync(int page)
    {
        await using var cmd = data.CreateCommand("""
            select u.id, u.email, u.display_name, u.status, u.created_at, u.last_seen_at,
                   coalesce((select string_agg(distinct i.provider, ', ') from app.user_identities i where i.user_id = u.id), '')
            from app.users u where u.status <> 'deleted' order by u.created_at, u.id limit @n offset @o
            """);
        cmd.Parameters.AddWithValue("n", UsersPerPage);
        cmd.Parameters.AddWithValue("o", (long)(page - 1) * UsersPerPage);
        await using var r = await cmd.ExecuteReaderAsync();
        var list = new List<UserRow>();
        while (await r.ReadAsync())
            list.Add(new UserRow(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetDateTime(4), r.IsDBNull(5) ? null : r.GetDateTime(5), r.GetString(6)));
        await using var count = data.CreateCommand("select count(id) from app.users where status <> 'deleted'");
        return (list, (long)(await count.ExecuteScalarAsync())!);
    }

    public const int UsersPerPage = 50;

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
        await using var cmd = data.CreateCommand("select default_currency::text, default_visibility, ledger_shows_all, locale, language, language_forced from app.system_settings");
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return new SystemSettings(r.GetString(0), r.GetString(1), r.GetBoolean(2), r.GetString(3), r.GetString(4), r.GetBoolean(5));
    }

    /// <summary>Saves the system defaults. The database refuses unknown currencies, visibilities and formats.</summary>
    public async Task SaveSettingsAsync(SystemSettings s, string adminName)
    {
        await using var conn = await data.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand("""
            update app.system_settings set default_currency = @c, default_visibility = @v, ledger_shows_all = @a, locale = @l, language = @g, language_forced = @f, updated_at = now()
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("c", s.DefaultCurrency);
            cmd.Parameters.AddWithValue("v", s.DefaultVisibility);
            cmd.Parameters.AddWithValue("a", s.LedgerShowsAll);
            cmd.Parameters.AddWithValue("l", s.Locale);
            cmd.Parameters.AddWithValue("g", s.Language);
            cmd.Parameters.AddWithValue("f", s.LanguageForced);
            await cmd.ExecuteNonQueryAsync();
        }
        await Audit.WriteAsync(conn, tx, "admin", adminName, "system.settings", null, s);
        await tx.CommitAsync();
    }

    public async Task<List<BackupAgentRow>> BackupAgentsAsync()
    {
        await using var cmd = data.CreateCommand("""
            select a.id, a.name, a.folder, a.every, to_char(a.at_time, 'HH24:MI'), a.keep_last, a.keep_months, a.paused, a.last_heartbeat_at, ok.at, ok.bytes,
              case when a.paused then 'paused' when a.folder is null then 'choose a folder'
                   when last.error is not null then 'the last backup failed: ' || case last.error when 'folder' then 'the folder can''t be written to'
                     when 'space' then 'not enough space' when 'server' then 'the server could not make the copy' when 'network' then 'the download was interrupted'
                     when 'checksum' then 'the file arrived damaged' else 'see the program''s log' end
                   when coalesce(ok.at, a.created_at) < now() - ('1 ' || a.every)::interval - interval '2 days' then 'the newest copy is too old'
                   when ok.at is null then 'no copy yet' end, a.version
            from app.backup_agents a
            left join lateral (select at, bytes from app.backup_runs where agent_id = a.id and error is null order by id desc limit 1) ok on true
            left join lateral (select error from app.backup_runs where agent_id = a.id order by id desc limit 1) last on true
            where a.revoked_at is null order by a.created_at
            """);
        await using var r = await cmd.ExecuteReaderAsync();
        var list = new List<BackupAgentRow>();
        while (await r.ReadAsync())
            list.Add(new BackupAgentRow(r.GetGuid(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt32(5), r.GetInt32(6),
                r.GetBoolean(7), r.IsDBNull(8) ? null : r.GetDateTime(8), r.IsDBNull(9) ? null : r.GetDateTime(9), r.IsDBNull(10) ? null : r.GetInt64(10),
                r.IsDBNull(11) ? null : r.GetString(11), r.IsDBNull(12) ? null : r.GetString(12)));
        // Too old for this server: that is the reason for whatever else is wrong.
        return [.. list.Select(a => Compatibility.Current.Agents[Compatibility.BackupAgent].Judge(a.Version, null) == Fit.UpdateNeeded ? a with { Problem = "update the program there" } : a)];
    }

    /// <summary>Which builds of the programs for people's computers are in use: sums, never whose (0032).</summary>
    public async Task<List<AgentBuildRow>> AgentBuildsAsync()
    {
        await using var cmd = data.CreateCommand("select r_agent, r_version, r_computers from app.agent_builds() order by r_agent, r_computers desc, r_version");
        await using var r = await cmd.ExecuteReaderAsync();
        var list = new List<AgentBuildRow>();
        while (await r.ReadAsync()) list.Add(new AgentBuildRow(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetInt64(2)));
        return list;
    }

    public async Task<string?> NewestMigrationAsync()
    {
        await using var cmd = data.CreateCommand("select max(name collate \"C\") from public.schema_migrations");
        return await cmd.ExecuteScalarAsync() as string;
    }

    /// <summary>Why the server's newest copy could not be made, or null.</summary>
    public async Task<string?> SystemBackupProblemAsync()
    {
        await using var cmd = data.CreateCommand("select coalesce(error, case when missing_files > 0 then 'files' end) from app.system_backups where finished_at is not null order by finished_at desc limit 1");
        return await cmd.ExecuteScalarAsync() switch
        {
            "key" => "BACKUP_AGE_RECIPIENT on the server is not a valid recovery key (age1…).",
            "files" => "The latest backup is missing documents because their files are not on the server's disk. After a restore, the files must be restored as well (docs/operations.md).",
            "space" => "The server does not have enough free disk space to create a backup.",
            string => "The server could not create the backup; see `docker compose logs backup`.",
            _ => null,
        };
    }

    /// <summary>The newest day with exchange rates, or null when none have been loaded.</summary>
    public async Task<DateOnly?> RatesUntilAsync()
    {
        await using var cmd = data.CreateCommand("select max(on_date) from app.exchange_rates where source = 'ecb'");
        return await cmd.ExecuteScalarAsync() switch { DateOnly d => d, DateTime d => DateOnly.FromDateTime(d), _ => null };
    }

    public async Task<FileSettings> FileSettingsAsync()
    {
        await using var cmd = data.CreateCommand("""
            select s.max_file_mb, s.max_person_mb, s.accepted_without_backup, app.files_open(), u.r_people, u.r_files, u.r_bytes from app.file_settings s, app.document_usage() u
            """);
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return new FileSettings(r.GetInt32(0), r.GetInt32(1), r.GetBoolean(2), r.GetBoolean(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6));
    }

    public Task SaveFileSettingsAsync(int maxFileMb, int maxPersonMb, bool acceptedWithoutBackup, string adminName) => ChangeAsync(
        "update app.file_settings set max_file_mb = @f, max_person_mb = @p, accepted_without_backup = @a", cmd =>
        {
            cmd.Parameters.AddWithValue("f", maxFileMb);
            cmd.Parameters.AddWithValue("p", maxPersonMb);
            cmd.Parameters.AddWithValue("a", acceptedWithoutBackup);
        }, adminName, acceptedWithoutBackup ? "files.settings_without_backup" : "files.settings", null);

    /// <summary>What is installed, and how many people use it (never who).</summary>
    public async Task<Dictionary<string, (string State, long People)>> PluginsAsync()
    {
        await using var cmd = data.CreateCommand("select p.id, p.state, coalesce(u.r_people, 0) from app.plugins p left join app.plugin_use() u on u.r_plugin = p.id");
        await using var r = await cmd.ExecuteReaderAsync();
        var found = new Dictionary<string, (string, long)>();
        while (await r.ReadAsync()) found[r.GetString(0)] = (r.GetString(1), r.GetInt64(2));
        return found;
    }

    public Task SetPluginAsync(string id, string state, string action, string adminName) => ChangeAsync(
        "insert into app.plugins (id, state) values (@id, @s) on conflict (id) do update set state = excluded.state, changed_at = now()", cmd =>
        {
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("s", state);
        }, adminName, action, id);

    /// <summary>With everything that belongs to it, for everybody. Also what opens a plugin's own storage, which is noise from then on.</summary>
    public Task DeletePluginAsync(string id, string adminName) => ChangeAsync("delete from app.plugins where id = @id", cmd => cmd.Parameters.AddWithValue("id", id), adminName, "plugin.delete", id);

    public Task AddBackupPairingAsync(byte[] codeHash, string? name, string adminName) => ChangeAsync(
        "insert into app.backup_agent_pairings (code_hash, user_id, system, name) values (@h, null, true, @n)", cmd =>
        {
            cmd.Parameters.AddWithValue("h", codeHash);
            cmd.Parameters.Add(new NpgsqlParameter("n", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)name ?? DBNull.Value });
        }, adminName, "backup.pairing", null);

    public Task<bool> SaveBackupAgentAsync(Guid id, string name, string? folder, string every, TimeOnly at, int keepLast, int keepMonths, bool paused, string adminName) => ChangeAsync("""
        update app.backup_agents set name = @n, folder = @f, every = @e, at_time = @t, keep_last = @l, keep_months = @m, paused = @p where id = @id and revoked_at is null
        """, cmd =>
        {
            cmd.Parameters.AddWithValue("n", name);
            cmd.Parameters.Add(new NpgsqlParameter("f", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)folder ?? DBNull.Value });
            cmd.Parameters.AddWithValue("e", every);
            cmd.Parameters.AddWithValue("t", at);
            cmd.Parameters.AddWithValue("l", keepLast);
            cmd.Parameters.AddWithValue("m", keepMonths);
            cmd.Parameters.AddWithValue("p", paused);
            cmd.Parameters.AddWithValue("id", id);
        }, adminName, "backup.settings", id.ToString());

    /// <param name="column">requested_at or revoked_at; never from a request.</param>
    public Task<bool> TouchBackupAgentAsync(Guid id, string column, string action, string adminName) => ChangeAsync(
        $"update app.backup_agents set {column} = now() where id = @id and revoked_at is null", cmd => cmd.Parameters.AddWithValue("id", id), adminName, action, id.ToString());

    /// <summary>One change and its line in the audit log, together. False when nothing was changed.</summary>
    private async Task<bool> ChangeAsync(string sql, Action<NpgsqlCommand> fill, string adminName, string action, string? target)
    {
        await using var conn = await data.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand(sql, conn, tx))
        {
            fill(cmd);
            if (await cmd.ExecuteNonQueryAsync() == 0) return false;
        }
        await Audit.WriteAsync(conn, tx, "admin", adminName, action, target);
        await tx.CommitAsync();
        return true;
    }

    public async Task SetUserStatusAsync(Guid userId, string status, string adminName)
    {
        if (status is not ("active" or "disabled")) throw new ArgumentOutOfRangeException(nameof(status));
        await using var conn = await data.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand("update app.users set status = @s where id = @id and status <> 'deleted'", conn, tx))
        {
            cmd.Parameters.AddWithValue("s", status);
            cmd.Parameters.AddWithValue("id", userId);
            await cmd.ExecuteNonQueryAsync();
        }
        await Audit.WriteAsync(conn, tx, "admin", adminName, "user.status", userId.ToString(), new { status });
        await tx.CommitAsync();
    }
}
