using Npgsql;

namespace Ctrack.Tests;

/// <summary>
/// The core promise of ctrack, tested against a real PostgreSQL: row-level security,
/// not the API, decides what each person and the admin can see.
/// Skipped (passes trivially) when CTRACK_TEST_PG is not set; CI always sets it.
/// </summary>
public class PrivacyTests
{
    [Fact]
    public async Task Amount_only_entry_hides_details_from_other_members_and_outsiders()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        var app = db.ConnectionString("ctrack_app");

        var ana = await Scalar<Guid>(app, null, "select app.resolve_user('google', 'ana', 'ana@example.com', 'Ana', true)");
        var luka = await Scalar<Guid>(app, null, "select app.resolve_user('entra', 't:luka', 'luka@example.com', 'Luka', false)");
        var eve = await Scalar<Guid>(app, null, "select app.resolve_user('google', 'eve', 'eve@example.com', 'Eve', true)");

        var account = await Scalar<Guid>(app, ana, $"insert into app.accounts (owner_id, name) values ('{ana}', 'Joint') returning id");
        await Exec(app, ana, $"insert into app.account_members (account_id, user_id, role) values ('{account}', '{luka}', 'contributor')");
        var gift = await Scalar<Guid>(app, ana, $"""
            insert into app.entries (account_id, created_by, kind, occurred_on, amount_minor, visibility)
            values ('{account}', '{ana}', 'expense', '2026-12-15', 3250, 'amount_only') returning id
            """);
        await Exec(app, ana, $"insert into app.entry_details (entry_id, payee_text, note) values ('{gift}', 'Bookshop', 'gift for Luka')");

        // Luka sees the amount (so the joint balance adds up) but not the details.
        Assert.Equal(3250L, await Scalar<long>(app, luka, $"select amount_minor from app.entries where id = '{gift}'"));
        Assert.Equal(0L, await Scalar<long>(app, luka, $"select count(*) from app.entry_details where entry_id = '{gift}'"));

        // Ana, the author, sees everything.
        Assert.Equal("gift for Luka", await Scalar<string>(app, ana, $"select note from app.entry_details where entry_id = '{gift}'"));

        // Eve is not on the account and sees nothing at all.
        Assert.Equal(0L, await Scalar<long>(app, eve, "select count(*) from app.entries"));
        Assert.Equal(0L, await Scalar<long>(app, eve, "select count(*) from app.accounts"));
    }

    [Fact]
    public async Task Members_cannot_write_entries_as_someone_else()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        var app = db.ConnectionString("ctrack_app");

        var ana = await Scalar<Guid>(app, null, "select app.resolve_user('google', 'ana', 'ana@example.com', 'Ana', true)");
        var luka = await Scalar<Guid>(app, null, "select app.resolve_user('google', 'luka', 'luka@example.com', 'Luka', true)");
        var account = await Scalar<Guid>(app, ana, $"insert into app.accounts (owner_id, name) values ('{ana}', 'Joint') returning id");
        await Exec(app, ana, $"insert into app.account_members (account_id, user_id, role) values ('{account}', '{luka}', 'contributor')");

        var ex = await Assert.ThrowsAsync<PostgresException>(() => Exec(app, luka, $"""
            insert into app.entries (account_id, created_by, kind, occurred_on, amount_minor)
            values ('{account}', '{ana}', 'expense', '2026-12-21', 100)
            """));
        Assert.Equal("42501", ex.SqlState);
    }

    [Fact]
    public async Task Admin_role_cannot_read_any_financial_data()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        var admin = db.ConnectionString("ctrack_admin");

        foreach (var table in new[] { "accounts", "entries", "entry_details", "categories", "payees", "cards" })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => Scalar<long>(admin, null, $"select count(*) from app.{table}"));
            Assert.Equal("42501", ex.SqlState);
        }

        // The user directory is visible, but only the granted columns.
        await Scalar<long>(admin, null, "select count(email) from app.users");
        var hidden = await Assert.ThrowsAsync<PostgresException>(() => Scalar<long>(admin, null, "select count(public_key) from app.users"));
        Assert.Equal("42501", hidden.SqlState);

        // The whole list of what it may read anything of. Whoever makes it longer has to think about it here.
        Assert.Equal("audit_log, backup_agents, backup_runs, currencies, exchange_rates, file_settings, integration_connections, jobs, plugins, sign_in_methods, sign_in_settings, system_backups, system_settings, user_identities, users",
            await Scalar<string>(db.ConnectionString("super"), null, """
                select string_agg(relname, ', ' order by relname) from pg_class
                where relnamespace = 'app'::regnamespace and relkind in ('r', 'v', 'm', 'p') and has_any_column_privilege('ctrack_admin', oid, 'select')
                """));
        // Nor through functions that run with the owner's rights. (agent_builds: how many computers run which build, never whose; VersionTests.)
        Assert.Equal("agent_builds, cancel_query, database_activity, document_usage, files_open, invite_local, plugin_use, sign_in_invitations, withdraw_invitation", await Scalar<string>(db.ConnectionString("super"), null, """
            select string_agg(proname, ', ' order by proname) from pg_proc
            where pronamespace = 'app'::regnamespace and prosecdef and prorettype <> 'trigger'::regtype and has_function_privilege('ctrack_admin', oid, 'execute')
            """));
        foreach (var role in new[] { "ctrack_app", "ctrack_worker" })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Scalar<long>(db.ConnectionString(role), null, "select count(*) from app.database_activity()"))).SqlState);
    }

    [Theory]
    [InlineData("select e.id from app.entries e where e.note = 'Ana''s secret' and amount_minor > 424242.75", "select e.id from app.entries e where e.note = ? and amount_minor > ?.?")]
    [InlineData("insert into app.payees (name) values ('secret'), (N'secret')", "insert into app.payees (name) values ( ? ), (N ? )")]
    [InlineData("select 'cut off secret", "select ?")]
    [InlineData("select 'a -- secret', 5", "select ?")]
    [InlineData(@"select E'it\'s secret', 5", "select E ?")]
    [InlineData("select $tag$ secret $tag$", "select ...")]
    [InlineData("select 1 as \"secret\"", "select ? as ...")]
    [InlineData("/* secret */ select 1", "...")]
    [InlineData("select $1, secretword, čebela, 0x5EC", "select ?, ?, ?, ?")]
    public async Task Queries_are_shown_without_their_values(string query, string shape)
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        await using var conn = new NpgsqlConnection(db.ConnectionString("super"));
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("select app.query_shape(@q)", conn);
        cmd.Parameters.AddWithValue("q", query);
        Assert.Equal(shape, await cmd.ExecuteScalarAsync());
    }

    /// <summary>In production the functions belong to ctrack_owner, not to a superuser as in the other tests.</summary>
    [Fact]
    public async Task Activity_works_with_the_rights_of_the_schemas_owner()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        var super = db.ConnectionString("super");
        await Exec(super, null, """
            do $$ begin
              perform pg_advisory_xact_lock(4242);
              if not exists (select from pg_roles where rolname = 'ctrack_owner') then create role ctrack_owner; end if;
            end $$;
            grant usage on schema app to ctrack_owner;
            alter function app.query_shape(text) owner to ctrack_owner;
            alter function app.database_activity() owner to ctrack_owner;
            alter function app.cancel_query(int, bigint) owner to ctrack_owner;
            revoke ctrack_app, ctrack_worker from ctrack_owner;
            """);
        var admin = db.ConnectionString("ctrack_admin");
        await using var app = new NpgsqlConnection(db.ConnectionString("ctrack_app"));
        await app.OpenAsync();
        await using var sleep = new NpgsqlCommand("select pg_sleep(30), 'secret'", app);
        var running = sleep.ExecuteScalarAsync();
        await Task.Delay(6000);

        // A server from before: who is connected, but not what they do. Nothing can be stopped, and nothing breaks.
        Assert.Equal("ctrack_app, no", await Scalar<string>(admin, null, "select r_role || case when r_state is null and r_query is null and r_can_cancel is not true then ', no' else ', yes' end from app.database_activity() where r_role like 'ctrack%'"));
        Assert.False(await Scalar<bool>(admin, null, "select app.cancel_query(r_pid, 1) from app.database_activity() where r_role like 'ctrack%'"));

        await Ctrack.Migrator.SystemBackup.AllowActivityAsync(super, default);
        await Ctrack.Migrator.SystemBackup.AllowActivityAsync(super, default);     // at every start
        Assert.Equal("active: select pg_sleep(?), ?", await Scalar<string>(admin, null, "select r_state || ': ' || r_query from app.database_activity() where r_role like 'ctrack%'"));
        Assert.False(await Scalar<bool>(admin, null, "select app.cancel_query(r_pid, r_started + 1) from app.database_activity() where r_role like 'ctrack%'"));
        Assert.True(await Scalar<bool>(admin, null, "select app.cancel_query(r_pid, r_started) from app.database_activity() where r_role like 'ctrack%'"));
        Assert.Equal("57014", (await Assert.ThrowsAsync<PostgresException>(() => running)).SqlState);
    }

    private static async Task Exec(string cs, Guid? asUser, string sql) => await Scalar<object?>(cs, asUser, sql);

    private static async Task<T> Scalar<T>(string cs, Guid? asUser, string sql)
    {
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        if (asUser is { } uid)
        {
            await using var set = new NpgsqlCommand($"select set_config('app.user_id', '{uid}', true)", conn, tx);
            await set.ExecuteNonQueryAsync();
        }
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        var result = await cmd.ExecuteScalarAsync();
        await tx.CommitAsync();
        return (T)result!;
    }
}
