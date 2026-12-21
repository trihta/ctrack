using Npgsql;

namespace Ctrack.Tests;

/// <summary>
/// Inventory rules against a real PostgreSQL: private purchases stay out of shared stock,
/// cost links follow entry visibility, the shopping list and receipt matching work, and the
/// admin role is refused on every inventory table.
/// </summary>
public class InventoryTests
{
    private sealed record Household(string App, Guid Ana, Guid Luka, Guid Eve, Guid Account, TestDatabase Db);

    private static async Task<Household> SetUpAsync()
    {
        var db = await TestDatabase.CreateAsync();
        var app = db.ConnectionString("ctrack_app");
        var ana = await Q.Scalar<Guid>(app, null, "select app.resolve_user('google', 'ana', 'ana@example.com', 'Ana', true)");
        var luka = await Q.Scalar<Guid>(app, null, "select app.resolve_user('google', 'luka', 'luka@example.com', 'Luka', true)");
        var eve = await Q.Scalar<Guid>(app, null, "select app.resolve_user('google', 'eve', 'eve@example.com', 'Eve', true)");
        var account = await Q.Scalar<Guid>(app, ana, $"insert into app.accounts (owner_id, name) values ('{ana}', 'Joint') returning id");
        await Q.Exec(app, ana, $"insert into app.account_members (account_id, user_id, role) values ('{account}', '{luka}', 'contributor')");
        return new Household(app, ana, luka, eve, account, db);
    }

    private static async Task<Guid> Entry(Household h, Guid by, long amount, string visibility = "account", string payee = "Mercator", string on = "2026-12-18")
    {
        var id = Guid.NewGuid();
        await Q.Exec(h.App, by, $"""
            insert into app.entries (id, account_id, created_by, kind, occurred_on, amount_minor, visibility)
            values ('{id}', '{h.Account}', '{by}', 'expense', '{on}', {amount}, '{visibility}')
            """);
        await Q.Exec(h.App, by, $"insert into app.entry_details (entry_id, payee_text) values ('{id}', '{payee}')");
        return id;
    }

    [Fact]
    public async Task Private_purchase_stays_out_of_shared_stock()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var h = await SetUpAsync();
        var milk = await Q.Scalar<Guid>(h.App, h.Ana, $"""
            insert into app.products (owner_id, shared_account_id, name, unit, track_mode)
            values ('{h.Ana}', '{h.Account}', 'Milk', 'l', 'stock') returning id
            """);

        var shared = await Entry(h, h.Ana, 258);
        await Q.Exec(h.App, h.Ana, $"select app.add_stock('{milk}', 2, 258, '2026-12-18', null, null, 'Mercator', '{shared}')");
        var secret = await Entry(h, h.Ana, 129, visibility: "amount_only", payee: "Spar");
        await Q.Exec(h.App, h.Ana, $"select app.add_stock('{milk}', 1, 129, '2026-12-19', null, null, 'Spar', '{secret}')");

        Assert.Equal(3m, await Q.Scalar<decimal>(h.App, h.Ana, $"select app.product_on_hand('{milk}')"));
        Assert.Equal(2m, await Q.Scalar<decimal>(h.App, h.Luka, $"select app.product_on_hand('{milk}')"));
        Assert.Equal(0L, await Q.Scalar<long>(h.App, h.Luka, "select count(*) from app.stock_batches where store = 'Spar'"));
        Assert.Equal(0L, await Q.Scalar<long>(h.App, h.Eve, "select count(*) from app.products"));
    }

    [Fact]
    public async Task Item_cost_links_follow_entry_visibility_and_roll_up_to_parents()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var h = await SetUpAsync();
        var flat = await Q.Scalar<Guid>(h.App, h.Ana, $"""
            insert into app.items (owner_id, shared_account_id, name, purchased_on, purchase_minor)
            values ('{h.Ana}', '{h.Account}', 'Apartment', '2020-05-01', 18000000) returning id
            """);
        var fridge = await Q.Scalar<Guid>(h.App, h.Ana, $"""
            insert into app.items (owner_id, shared_account_id, parent_id, name, purchased_on, purchase_minor, valuation, useful_life_months)
            values ('{h.Ana}', '{h.Account}', '{flat}', 'Fridge', current_date - interval '24 months', 60000, 'linear', 120) returning id
            """);
        await Q.Exec(h.App, h.Ana, $"insert into app.payees (owner_id, shared_account_id, name, default_item_id) values ('{h.Ana}', '{h.Account}', 'Elektro Ljubljana', '{flat}')");

        // Electricity is attached automatically through the payee's default item.
        var power = await Entry(h, h.Ana, 9640, payee: "Elektro Ljubljana");
        Assert.Equal(1, await Q.Scalar<int>(h.App, h.Ana, $"select app.auto_link_entry('{power}')"));

        // Luka pays a repair privately and attaches it to the fridge.
        var repair = await Entry(h, h.Luka, 8000, visibility: "amount_only", payee: "Servis");
        await Q.Exec(h.App, h.Luka, $"insert into app.entry_item_links (entry_id, item_id) values ('{repair}', '{fridge}')");

        // Luka sees both costs rolled up to the apartment; Ana cannot see the private repair link.
        Assert.Equal(17640L, await Q.Scalar<long>(h.App, h.Luka, $"select attached_minor from app.item_costs('{flat}')"));
        Assert.Equal(9640L, await Q.Scalar<long>(h.App, h.Ana, $"select attached_minor from app.item_costs('{flat}')"));
        Assert.Equal(18069640L, await Q.Scalar<long>(h.App, h.Ana, $"select total_cost_minor from app.item_costs('{flat}')"));

        // Straight-line value after 2 of 10 years.
        Assert.Equal(48000L, await Q.Scalar<long>(h.App, h.Ana, $"select app.asset_value('{fridge}')"));
    }

    [Fact]
    public async Task Low_stock_goes_on_shopping_list_and_receipt_ticks_it_off()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var h = await SetUpAsync();
        var milk = await Q.Scalar<Guid>(h.App, h.Ana, $"""
            insert into app.products (owner_id, shared_account_id, name, unit, track_mode, min_qty, keeps_opened_days)
            values ('{h.Ana}', '{h.Account}', 'Milk', 'l', 'stock', 2, 5) returning id
            """);

        // First receipt: the line is unknown, Ana matches it once and ctrack learns the alias.
        var e1 = await Entry(h, h.Ana, 238, on: "2026-06-10");
        var r1 = await Q.Scalar<Guid>(h.App, h.Ana, $$"""
            select app.ingest_receipt('{{e1}}', 'Mercator', '2026-06-10', 238, '[{"text": "MLEKO 3,5% 1L", "qty": 2, "totalMinor": 238}]')
            """);
        var line = await Q.Scalar<long>(h.App, h.Ana, $"select id from app.receipt_lines where receipt_id = '{r1}'");
        await Q.Exec(h.App, h.Ana, $"select app.match_receipt_line({line}, '{milk}', true)");
        Assert.Equal(2m, await Q.Scalar<decimal>(h.App, h.Ana, $"select app.product_on_hand('{milk}')"));

        // Luka throws one away and uses the other: stock falls below the minimum.
        var batch = await Q.Scalar<Guid>(h.App, h.Luka, $"select id from app.stock_batches where product_id = '{milk}'");
        await Q.Exec(h.App, h.Luka, $"select app.consume('{batch}', 1, 'discard', 'expired')");
        await Q.Exec(h.App, h.Luka, $"select app.consume('{batch}', 1, 'use')");
        Assert.Equal(1L, await Q.Scalar<long>(h.App, h.Ana, $"select count(*) from app.shopping_items where product_id = '{milk}' and done_at is null and source = 'low_stock'"));
        Assert.Equal(119L, await Q.Scalar<long>(h.App, h.Ana, "select app.waste_minor('2000-01-01', '2100-01-01')"));

        // Second receipt is matched automatically, adds stock, and ticks the shopping item off.
        var e2 = await Entry(h, h.Ana, 258, on: "2026-12-18");
        await Q.Exec(h.App, h.Ana, $$"""
            select app.ingest_receipt('{{e2}}', 'Mercator', '2026-12-18', 258, '[{"text": "mleko 3,5% 1l", "qty": 2, "totalMinor": 258}]')
            """);
        Assert.Equal(2m, await Q.Scalar<decimal>(h.App, h.Ana, $"select app.product_on_hand('{milk}')"));
        Assert.Equal(0L, await Q.Scalar<long>(h.App, h.Ana, $"select count(*) from app.shopping_items where product_id = '{milk}' and done_at is null"));

        // Price per litre went from 1.19 to 1.29: index 108.4.
        Assert.Equal(108.4m, await Q.Scalar<decimal>(h.App, h.Ana, "select app.basket_index('2026-06-01', '2026-07-01', '2026-12-01', '2027-01-01')"));
    }

    [Fact]
    public async Task Admin_and_outsiders_cannot_read_inventory()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var h = await SetUpAsync();
        await Q.Exec(h.App, h.Ana, $"insert into app.items (owner_id, shared_account_id, name) values ('{h.Ana}', '{h.Account}', 'Car')");
        await Q.Exec(h.App, h.Ana, $"insert into app.shopping_items (owner_id, shared_account_id, text) values ('{h.Ana}', '{h.Account}', 'Bread')");

        Assert.Equal(0L, await Q.Scalar<long>(h.App, h.Eve, "select count(*) from app.items"));
        Assert.Equal(0L, await Q.Scalar<long>(h.App, h.Eve, "select count(*) from app.shopping_items"));
        Assert.Equal(1L, await Q.Scalar<long>(h.App, h.Luka, "select count(*) from app.items"));

        var admin = h.Db.ConnectionString("ctrack_admin");
        foreach (var table in new[] { "locations", "items", "entry_item_links", "products", "product_aliases", "receipts",
                     "receipt_lines", "stock_batches", "stock_movements", "recurring_costs", "shopping_items", "receipt_scans" })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => Q.Scalar<long>(admin, null, $"select count(*) from app.{table}"));
            Assert.Equal("42501", ex.SqlState);
        }
    }
}

/// <summary>Runs one statement in its own transaction, optionally as a ctrack user.</summary>
internal static class Q
{
    public static async Task Exec(string cs, Guid? asUser, string sql) => await Scalar<object?>(cs, asUser, sql);

    public static async Task<T> Scalar<T>(string cs, Guid? asUser, string sql)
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
        return result is null || result is DBNull ? default! : (T)Convert.ChangeType(result, typeof(T) == typeof(object) ? result.GetType() : Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T))!;
    }
}
