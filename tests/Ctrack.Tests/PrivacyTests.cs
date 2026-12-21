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
