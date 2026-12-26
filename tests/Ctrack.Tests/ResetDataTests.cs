using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Ctrack.Tests;

public sealed class ResetDataTests
{
    [Fact]
    public async Task A_loan_that_is_paid_from_an_account_goes_too()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        var (app, super) = (db.ConnectionString("ctrack_app"), db.ConnectionString("super"));
        foreach (var (name, call) in new[] { ("ana", "reset_my_data"), ("bor", "delete_my_account") })
        {
            var me = await Q.Scalar<Guid>(app, null, $"select app.resolve_user('google', '{name}', '{name}@example.com', '{name}', true)");
            var pay = await Q.Scalar<Guid>(app, me, $"insert into app.accounts (owner_id, name) values ('{me}', 'Current') returning id");
            var loan = await Q.Scalar<Guid>(app, me, $"insert into app.accounts (owner_id, name, type, opening_minor) values ('{me}', 'Loan', 'loan', -500000) returning id");
            await Q.Exec(app, me, $"select app.loan_set_terms('{loan}', 'annuity', current_date + 10, 3, 24, null, null, null, '{pay}')");
            await Q.Exec(app, me, $"select app.{call}()");
            Assert.Equal(0, await Q.Scalar<long>(super, null, $"select count(*) from app.accounts where owner_id = '{me}'"));
        }
        Assert.Equal(0, await Q.Scalar<long>(super, null, "select count(*) from app.loan_terms"));
    }

    [Fact]
    public async Task Everything_of_ones_own_goes_and_others_keep_theirs()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var (ana, bor) = (await api.UserAsync("ana"), await api.UserAsync("bor"));
        var (a, b) = (api.As(ana), api.As(bor));
        var super = api.Db.ConnectionString("super");
        Task<long> CountAsync(string from) => Q.Scalar<long>(super, null, $"select count(*) from app.{from}");

        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await Q.Exec(super, null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{bor}', 'member')");
        var mine = (await a.PostJsonAsync("/api/accounts", new { name = "Ana", currency = "EUR", openingMinor = 100000 })).Id();
        var shared = (await a.PostJsonAsync("/api/accounts", new { name = "Household", currency = "EUR" })).Id();
        await a.PostJsonAsync($"/api/communities/{home}/hand-over", new { kind = "account", recordId = shared });
        var his = (await b.PostJsonAsync("/api/accounts", new { name = "Bor", currency = "EUR", openingMinor = 5000 })).Id();
        await Q.Exec(super, null, $"insert into app.account_members (account_id, user_id, role) values ('{his}', '{ana}', 'contributor'), ('{mine}', '{bor}', 'contributor')");
        Task EntryAsync(Guid by, Guid from, Guid? to, string kind, int amount) => Q.Exec(super, null,
            $"insert into app.entries (account_id, to_account_id, created_by, kind, occurred_on, amount_minor) values ('{from}', {(to is null ? "null" : $"'{to}'")}, '{by}', '{kind}', current_date, {amount})");
        await EntryAsync(ana, mine, null, "expense", 1000);
        await EntryAsync(bor, mine, null, "expense", 200);
        await EntryAsync(ana, mine, his, "transfer", 3000);
        await EntryAsync(bor, his, mine, "transfer", 500);
        await EntryAsync(ana, mine, shared, "transfer", 7000);
        await EntryAsync(ana, shared, null, "expense", 900);

        // Shared with the household, and used by Bor for something of his own.
        var car = (await a.PostJsonAsync("/api/items", new { name = "Car" })).Id();
        var food = (await a.PostJsonAsync("/api/categories", new { name = "Food" })).Id();
        await Q.Exec(super, null, $"update app.items set community_id = '{home}' where id = '{car}'; update app.categories set community_id = '{home}' where id = '{food}'");
        await b.PostJsonAsync("/api/recurring", new { name = "Insurance", intervalUnit = "year", nextDue = "2027-05-01", expectedMinor = 40000, itemId = car });
        var forecast = (await b.PostJsonAsync("/api/forecasts", new { name = "2027", currency = "EUR", start = "2027-01", months = 12, parts = 1 })).Id();
        await b.PostJsonAsync($"/api/forecasts/{forecast}/rows", new { kind = "expense", categoryId = food, amounts = new[] { 480000 } });
        await a.PostJsonAsync("/api/shopping", new { text = "Milk" });
        await a.PostJsonAsync("/api/shopping-lists", new { name = "Weekend" });
        await a.PostJsonAsync("/api/projects", new { name = "Garden", currency = "EUR" });
        await a.PostJsonAsync("/api/cost-centres", new { name = "Dog", currency = "EUR" });
        await b.PostJsonAsync("/api/shopping", new { text = "Bread" });

        async Task<string> BalancesAsync(HttpClient who) => string.Join(", ", (await who.GetJsonAsync("/api/accounts")).EnumerateArray()
            .Select(x => $"{x.GetProperty("name").GetString()} {x.GetProperty("balanceMinor").GetInt64()}").Where(x => !x.StartsWith("Ana")).Order());
        var before = await BalancesAsync(b);
        Assert.Equal("Bor 7500, Household 6100", before);
        var app = api.Db.ConnectionString("ctrack_app");
        Assert.Equal("1 2 1", await Q.Scalar<string>(app, ana, "select accounts || ' ' || entries || ' ' || others from app.my_data_counts()"));

        await Q.Exec(app, ana, "select app.reset_my_data()");

        Assert.Equal(before, await BalancesAsync(b));
        Assert.Equal(before, await BalancesAsync(a)); // still a member of both
        foreach (var table in new[] { "accounts", "items", "categories", "shopping_items", "shopping_lists", "projects", "recurring_costs", "forecasts", "cost_centres" })
            Assert.Equal((table, 0L), (table, await CountAsync($"{table} where owner_id = '{ana}'")));
        Assert.Equal(1L, await CountAsync($"communities c join app.community_members m on m.community_id = c.id and m.user_id = '{ana}' and m.role = 'owner'"));
        Assert.Equal(1L, await CountAsync("recurring_costs where name = 'Insurance' and item_id is null"));
        Assert.Equal(1L, await CountAsync("forecast_rows where label = 'Deleted'"));
        Assert.Equal(1L, await CountAsync("shopping_items where text = 'Bread'"));
        // One can start again, and doing it twice harms nobody.
        await a.PostJsonAsync("/api/accounts", new { name = "New", currency = "EUR" });
        await Q.Exec(app, ana, "select app.reset_my_data()");
        Assert.Equal(before, await BalancesAsync(b));
    }

    [Fact]
    public async Task Every_table_with_an_owner_is_thought_of()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        // Agents stay on purpose. A new table goes into app.reset_my_data, or here.
        Assert.Equal("backup_agents,ocr_agents", await Q.Scalar<string>(db.ConnectionString("super"), null, """
            select string_agg(c.relname::text, ',' order by c.relname::text) from pg_class c join pg_attribute a on a.attrelid = c.oid and a.attname = 'owner_id'
            where c.relnamespace = 'app'::regnamespace and c.relkind = 'r' and c.relname <> 'accounts'
              and position('''' || c.relname || '''' in split_part((select prosrc from pg_proc where proname = 'reset_my_data'), 'Everything else one owns', 2)) = 0
              and position('app.' || c.relname || ' ' in split_part((select prosrc from pg_proc where proname = 'reset_my_data'), 'Everything else one owns', 2)) = 0
            """));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Q.Exec(db.ConnectionString("ctrack_admin"), null, "select app.reset_my_data()"));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Q.Exec(db.ConnectionString("ctrack_app"), null, "select app.reset_my_data()"));
    }

    [Fact]
    public async Task It_takes_a_fresh_proof_and_the_word()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var f = await SignInFactory.StartAsync();
        var (browser, id, _) = await f.JoinAsync();
        await Q.Exec(f.App, id, $"insert into app.categories (owner_id, name) values ('{id}', 'Food')");
        Task<long> LeftAsync() => Q.Scalar<long>(f.Super, null, "select count(*) from app.categories");
        async Task<HttpStatusCode> ResetAsync(string word) => (await browser.PostAsJsonAsync("/api/sign-in/reset-data", new { confirm = word })).StatusCode;

        // What opens a plugin's storage goes too, also when the plugin can't be reached.
        await Q.Exec(f.Super, null, $"insert into app.plugins (id) values ('bank'); insert into app.plugin_people (user_id, plugin) values ('{id}', 'bank'); insert into app.plugin_boxes (user_id, plugin, part) values ('{id}', 'bank', decode(repeat('ab', 32), 'hex')); insert into app.plugin_computers (user_id, plugin, token_hash, paired_at) values ('{id}', 'bank', decode(repeat('ab', 32), 'hex'), now())");
        Task<long> OpensAsync() => Q.Scalar<long>(f.Super, null, "select (select count(*) from app.plugin_boxes) + (select count(*) from app.plugin_computers)");

        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/sign-in/my-data")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, await ResetAsync("yes"));
        Assert.Equal(1L, await LeftAsync());
        Assert.Equal(2L, await OpensAsync());
        var done = await browser.PostAsJsonAsync("/api/sign-in/reset-data", new { confirm = "RESET" });
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        await LeftElsewhereAsync(done);
        Assert.Equal((0L, 0L), (await LeftAsync(), await OpensAsync()));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/me")).StatusCode);
    }

    private static async Task LeftElsewhereAsync(HttpResponseMessage done)
    {
        var said = await done.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("may remain valid until they expire", said.GetProperty("say").GetString());
        Assert.Equal("ctrack-bank forget", Assert.Single(said.GetProperty("commands").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task Deleting_the_account_takes_the_way_in_and_leaves_others_their_figures()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var f = await SignInFactory.StartAsync();
        var (browser, ana, _) = await f.JoinAsync();
        var bor = await Q.Scalar<Guid>(f.Super, null, "insert into app.users (email, display_name) values ('bor@example.com', 'Bor') returning id");
        async Task<HttpResponseMessage> DeleteAsync(string word) => await browser.PostAsJsonAsync("/api/sign-in/delete-account", new { confirm = word });
        Task<long> CountAsync(string from) => Q.Scalar<long>(f.Super, null, $"select count(*) from app.{from}");

        var home = await Q.Scalar<Guid>(f.App, ana, "insert into app.communities (name) values ('Home') returning id");
        await Q.Exec(f.App, ana, "insert into app.communities (name) values ('Alone')");
        await Q.Exec(f.App, ana, $"insert into app.categories (owner_id, name) values ('{ana}', 'Food')");
        await Q.Exec(f.App, ana, $"insert into app.user_preferences (user_id, language) values ('{ana}', 'sl')");
        await Q.Exec(f.Super, null, $"""
            insert into app.community_members (community_id, user_id, role) values ('{home}', '{bor}', 'member');
            insert into app.accounts (id, name, type, currency, owner_id) values ('{bor}', 'Bor', 'cash', 'EUR', '{bor}');
            insert into app.entries (account_id, created_by, kind, occurred_on, amount_minor) values ('{bor}', '{ana}', 'expense', current_date, 500);
            insert into app.ocr_agents (owner_id, name, token_hash) values ('{ana}', 'PC', 'x');
            """);

        Assert.Equal(HttpStatusCode.BadRequest, (await DeleteAsync("yes")).StatusCode);
        // Somebody else is in there: nothing happens until it is passed on.
        Assert.Contains("Home", await browser.GetStringAsync("/api/sign-in/to-pass-on"));
        Assert.Equal(HttpStatusCode.Conflict, (await DeleteAsync("DELETE")).StatusCode);
        Assert.Equal(1L, await CountAsync("categories"));
        await Q.Exec(f.Super, null, $"update app.community_members set role = case when user_id = '{bor}' then 'owner' else 'admin' end where community_id = '{home}'");

        // The plugin can't be reached: the account goes all the same, and the answer says what may be left elsewhere.
        await Q.Exec(f.Super, null, $"insert into app.plugins (id) values ('bank'); insert into app.plugin_boxes (user_id, plugin, part) values ('{ana}', 'bank', decode(repeat('ab', 32), 'hex')); insert into app.plugin_computers (user_id, plugin, token_hash, paired_at) values ('{ana}', 'bank', decode(repeat('ab', 32), 'hex'), now())");
        var done = await DeleteAsync("DELETE");
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        await LeftElsewhereAsync(done);

        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/me")).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await SignInFactory.SignInAsync(f.Browser())).StatusCode);
        foreach (var gone in new[] { "categories", "user_preferences", "ocr_agents", "local_accounts", $"sessions where user_id = '{ana}'", $"community_members where user_id = '{ana}'", "communities where name = 'Alone'", "users where email ilike '%ana%' or display_name ilike '%ana%'" })
            Assert.Equal((gone, 0L), (gone, await CountAsync(gone)));
        Assert.Equal(500L, await Q.Scalar<long>(f.App, bor, "select sum(amount_minor)::bigint from app.entries"));
        Assert.Equal("Deleted user deleted", await Q.Scalar<string>(f.Super, null, $"select display_name || ' ' || status from app.users where id = '{ana}'"));
        // The console neither lists nor revives it.
        Assert.DoesNotContain((await f.Console().UsersAsync(1)).Rows, u => u.Id == ana);
        // Somebody who invites the same address again gets a new, empty account.
        var (again, id, _) = await f.JoinAsync();
        Assert.NotEqual(ana, id);
        Assert.Equal(HttpStatusCode.OK, (await again.GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public async Task Nothing_is_left_of_somebody_who_entered_nothing_for_others()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var ana = await api.UserAsync("ana");
        await api.As(ana).PostJsonAsync("/api/accounts", new { name = "Everyday" });
        await Q.Exec(api.Db.ConnectionString("ctrack_app"), ana, "select app.delete_my_account()");
        Assert.Equal(0L, await Q.Scalar<long>(api.Db.ConnectionString("super"), null, $"select count(*) from app.users where id = '{ana}'"));
    }
}
