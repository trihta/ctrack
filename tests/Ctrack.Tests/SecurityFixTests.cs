using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ctrack.Api;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>What became stricter after the security review of 2026-12-23 (migration 0029), from the side of who must not.</summary>
public sealed class SecurityFixTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ctrack-files-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>Every table whose records can be shared on an account, with what a record needs besides its owner.</summary>
    private static readonly (string Table, string Columns, string Values)[] Shared =
    [
        ("categories", "name", "'x'"), ("payees", "name", "'x'"), ("locations", "name", "'x'"), ("location_types", "name", "'x'"), ("items", "name", "'x'"), ("products", "name", "'x'"),
        ("recurring_costs", "name, next_due", "'x', '2027-01-01'"), ("shopping_items", "text", "'x'"), ("shopping_lists", "name", "'x'"), ("projects", "name, currency", "'x', 'EUR'"),
        ("documents", "title", "'x'"), ("forecasts", "name, currency, starts_on, months, parts", "'x', 'EUR', '2027-01-01', 1, 1"),
    ];

    private sealed record House(ApiFactory Api, string App, string Super, Guid Ana, Guid Bor, Guid Eva, Guid Home, Guid AnaAccount, Guid BorAccount) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Api.DisposeAsync();
    }

    /// <summary>Ana owns the community Home, Bor is a member, Eva is nobody there, but she is on Bor's own account.</summary>
    private static async Task<House> SetUpAsync(string? before = null, IReadOnlyDictionary<string, string?>? settings = null)
    {
        var api = new ApiFactory(await TestDatabase.CreateAsync(before), settings);
        var (app, super) = (api.Db.ConnectionString("ctrack_app"), api.Db.ConnectionString("super"));
        var (ana, bor, eva) = (await api.UserAsync("ana"), await api.UserAsync("bor"), await api.UserAsync("eva"));
        var home = await Q.Scalar<Guid>(app, ana, "insert into app.communities (name) values ('Home') returning id");
        await Q.Exec(super, null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{bor}', 'member')");
        var anas = await Q.Scalar<Guid>(app, ana, $"insert into app.accounts (owner_id, name, community_id) values ('{ana}', 'Shared', '{home}') returning id");
        var bors = await Q.Scalar<Guid>(app, bor, $"insert into app.accounts (owner_id, name) values ('{bor}', 'Bor') returning id");
        await Q.Exec(app, bor, $"insert into app.account_members (account_id, user_id, role) values ('{bors}', '{eva}', 'viewer')");
        return new House(api, app, super, ana, bor, eva, home, anas, bors);
    }

    private static async Task RefusedAsync(string cs, Guid? user, string sql, string state = "42501")
    {
        var ex = await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(cs, user, sql));
        Assert.True(state == ex.SqlState, $"{ex.SqlState} {ex.MessageText}: {sql}");
    }

    private static async Task<Guid> EntryAsync(House h, Guid by, Guid account, string visibility = "account")
    {
        var id = await Q.Scalar<Guid>(h.App, by, $"""
            insert into app.entries (account_id, created_by, kind, occurred_on, amount_minor, currency, visibility)
            values ('{account}', '{by}', 'expense', current_date, 999, 'EUR', '{visibility}') returning id
            """);
        await Q.Exec(h.App, by, $"insert into app.entry_details (entry_id, payee_text) values ('{id}', 'SECRET')");
        return id;
    }

    // ---------- who a record is shared with ----------
    [Fact]
    public async Task Only_its_owner_shares_a_record_on_an_account_and_only_on_ones_own()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync();
        foreach (var (table, columns, values) in Shared)
        {
            var hers = await Q.Scalar<Guid>(h.Super, h.Ana, $"insert into app.{table} (owner_id, community_id, {columns}) values ('{h.Ana}', '{h.Home}', {values}) returning id");
            var ours = await Q.Scalar<Guid>(h.Super, h.Ana, $"insert into app.{table} (community_id, {columns}) values ('{h.Home}', {values}) returning id");
            var may = await Q.Scalar<bool>(h.Super, null, $"select has_column_privilege('ctrack_app', 'app.{table}', 'shared_account_id', 'update')");
            // Somebody else's.
            await RefusedAsync(h.App, h.Bor, $"update app.{table} set shared_account_id = '{h.BorAccount}' where id = '{hers}'");
            // The community's: nobody. Asked for by a member or by its owner, it stays as it is.
            foreach (var (who, account) in new[] { (h.Bor, h.BorAccount), (h.Ana, h.AnaAccount) })
            {
                if (may) await Q.Exec(h.App, who, $"update app.{table} set shared_account_id = '{account}' where id = '{ours}'");
                else await RefusedAsync(h.App, who, $"update app.{table} set shared_account_id = '{account}' where id = '{ours}'");
            }
            Assert.Equal(0L, await Q.Scalar<long>(h.Super, null, $"select count(*) from app.{table} where shared_account_id is not null"));
            Assert.Equal(0L, await Q.Scalar<long>(h.App, h.Eva, $"select count(*) from app.{table}"));
            // One's own, but on somebody else's account.
            await RefusedAsync(h.App, h.Ana, $"update app.{table} set shared_account_id = '{h.BorAccount}' where id = '{hers}'");
            // Its owner may.
            if (may) await Q.Exec(h.App, h.Ana, $"update app.{table} set shared_account_id = '{h.AnaAccount}' where id = '{hers}'");
            // A new one in somebody else's name, or the community's on an account.
            await RefusedAsync(h.App, h.Bor, $"insert into app.{table} (owner_id, community_id, {columns}) values ('{h.Ana}', '{h.Home}', {values})");
            await RefusedAsync(h.Super, h.Ana, $"insert into app.{table} (community_id, shared_account_id, {columns}) values ('{h.Home}', '{h.AnaAccount}', {values})", "23514");
        }
    }

    [Fact]
    public async Task A_member_can_still_change_a_shared_record_and_its_sharing_stays()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync();
        var (a, b) = (h.Api.As(h.Ana), h.Api.As(h.Bor));
        foreach (var path in new[] { "items", "products", "payees" })
        {
            var id = (await a.PostJsonAsync($"/api/{path}", new { name = "Before", communityId = h.Home, sharedAccountId = h.AnaAccount })).Id();
            // What an older page would send, and what somebody would make up.
            foreach (var sent in new Guid?[] { null, h.BorAccount, h.AnaAccount })
                Assert.Equal(HttpStatusCode.NoContent, (await b.PutAsJsonAsync($"/api/{path}/{id}", new { name = "After", communityId = h.Home, sharedAccountId = sent })).StatusCode);
            var seen = (await a.GetJsonAsync($"/api/{path}")).EnumerateArray().Single(x => x.Id() == id);
            Assert.Equal(("After", h.AnaAccount), (seen.GetProperty("name").GetString(), seen.GetProperty("sharedAccountId").GetGuid()));
            Assert.Empty((await h.Api.As(h.Eva).GetJsonAsync($"/api/{path}")).EnumerateArray());
            // Its owner changes it.
            Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/{path}/{id}", new { name = "After", communityId = h.Home, sharedAccountId = (Guid?)null })).StatusCode);
            Assert.Equal(JsonValueKind.Null, (await a.GetJsonAsync($"/api/{path}")).EnumerateArray().Single(x => x.Id() == id).GetProperty("sharedAccountId").ValueKind);
        }
        // A line on somebody else's shared list still takes the list's home.
        var list = (await a.PostJsonAsync("/api/shopping-lists", new { name = "Weekend", communityId = h.Home })).Id();
        await b.PostJsonAsync("/api/shopping", new { text = "Bread", listId = list });
        Assert.Contains((await a.GetJsonAsync("/api/shopping")).EnumerateArray(), x => x.GetProperty("text").GetString() == "Bread");
    }

    [Fact]
    public async Task Foreign_shares_go_with_the_upgrade_and_ones_own_stay()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync("0029");
        async Task<Guid> ItemAsync(string owner, string community, Guid account, string name) =>
            await Q.Scalar<Guid>(h.Super, null, $"insert into app.items (owner_id, community_id, shared_account_id, name) values ({owner}, {community}, '{account}', '{name.Replace("'", "''")}') returning id");
        await ItemAsync($"'{h.Ana}'", $"'{h.Home}'", h.BorAccount, "Ana's on Bor's account");
        await ItemAsync("null", $"'{h.Home}'", h.BorAccount, "The community's on Bor's account");
        await ItemAsync($"'{h.Ana}'", "null", h.AnaAccount, "Ana's on her account");
        await ItemAsync($"'{h.Bor}'", "null", h.AnaAccount, "Bor's on the shared account");
        await ItemAsync($"'{h.Bor}'", "null", h.BorAccount, "Bor's on his account");
        await Q.Exec(h.Super, null, $"insert into app.payees (owner_id, name) values ('{h.Ana}', repeat('x', 5000))"); // an old one over today's limit

        await h.Api.Db.UpgradeAsync();

        Task<string> LeftAsync() => Q.Scalar<string>(h.Super, null, "select string_agg(name, ', ' order by name) from app.items where shared_account_id is not null");
        Assert.Equal("Ana's on her account, Bor's on his account, Bor's on the shared account", await LeftAsync());
        Assert.Equal(0L, await Q.Scalar<long>(h.App, h.Eva, "select count(*) from app.items where name like '%Bor''s account'"));
        Assert.Equal(5000, await Q.Scalar<int>(h.Super, null, "select max(length(name)) from app.payees"));

        // Leaving the community takes along what was shared on its accounts too.
        await Q.Exec(h.App, h.Ana, $"delete from app.community_members where community_id = '{h.Home}' and user_id = '{h.Bor}'");
        Assert.Equal("Ana's on her account, Bor's on his account", await LeftAsync());
        // So does leaving a single account.
        await Q.Exec(h.App, h.Bor, $"update app.account_members set role = 'contributor' where account_id = '{h.BorAccount}' and user_id = '{h.Eva}'");
        await Q.Exec(h.App, h.Eva, $"insert into app.items (owner_id, shared_account_id, name) values ('{h.Eva}', '{h.BorAccount}', 'Eva''s')");
        Assert.Equal(1L, await Q.Scalar<long>(h.App, h.Bor, "select count(*) from app.items where name = 'Eva''s'"));
        await Q.Exec(h.App, h.Eva, $"delete from app.account_members where account_id = '{h.BorAccount}' and user_id = '{h.Eva}'");
        Assert.Equal(0L, await Q.Scalar<long>(h.App, h.Bor, "select count(*) from app.items where name = 'Eva''s'"));
        Assert.Equal(1L, await Q.Scalar<long>(h.App, h.Eva, "select count(*) from app.items where name = 'Eva''s'"));
    }

    [Fact]
    public async Task A_manager_of_an_account_does_not_share_it()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync();
        await Q.Exec(h.App, h.Bor, $"update app.account_members set role = 'manager' where account_id = '{h.BorAccount}' and user_id = '{h.Eva}'");
        var evas = await Q.Scalar<Guid>(h.App, h.Eva, "insert into app.communities (name) values ('Eva''s') returning id");
        Assert.Equal(HttpStatusCode.NotFound, (await h.Api.As(h.Eva).PutAsJsonAsync($"/api/accounts/{h.BorAccount}/community", new { communityId = evas, role = "manager" })).StatusCode);
        await RefusedAsync(h.App, h.Eva, $"update app.accounts set community_id = '{evas}' where id = '{h.BorAccount}'");
        await RefusedAsync(h.App, h.Eva, $"update app.accounts set community_role = 'viewer' where id = '{h.BorAccount}'");
        await Q.Exec(h.App, h.Eva, $"update app.accounts set name = 'Renamed' where id = '{h.BorAccount}'"); // what a manager is for
        Assert.Equal(HttpStatusCode.NoContent, (await h.Api.As(h.Bor).PutAsJsonAsync($"/api/accounts/{h.BorAccount}/community", new { communityId = h.Home, role = "viewer" })).StatusCode);
        // On an account the community owns, its admins say what members may do.
        await h.Api.As(h.Ana).PostAsJsonAsync($"/api/communities/{h.Home}/hand-over", new { kind = "account", recordId = h.AnaAccount });
        Assert.Equal(HttpStatusCode.NoContent, (await h.Api.As(h.Ana).PutAsJsonAsync($"/api/accounts/{h.AnaAccount}/community", new { communityId = h.Home, role = "viewer" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Api.As(h.Bor).PutAsJsonAsync($"/api/accounts/{h.AnaAccount}/community", new { communityId = h.Home, role = "manager" })).StatusCode);
    }

    [Fact]
    public async Task What_runs_low_goes_on_its_owners_list_once_whoever_used_it_up()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync();
        var milk = await Q.Scalar<Guid>(h.App, h.Ana, $"insert into app.products (owner_id, community_id, name, track_mode, min_qty) values ('{h.Ana}', '{h.Home}', 'Milk', 'stock', 1) returning id");
        for (var i = 0; i < 2; i++) await Q.Exec(h.App, h.Bor, $"select app.add_low_stock('{milk}')");
        await Q.Exec(h.App, h.Eva, $"select app.add_low_stock('{milk}')");
        Assert.Equal(1L, await Q.Scalar<long>(h.Super, null, $"select count(*) from app.shopping_items where owner_id = '{h.Ana}' and community_id = '{h.Home}' and source = 'low_stock'"));
    }

    // ---------- entries ----------
    [Fact]
    public async Task Chosen_people_see_details_only_while_they_see_the_entry()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync();
        var entry = await EntryAsync(h, h.Ana, h.AnaAccount, "custom");
        await Q.Exec(h.App, h.Ana, $"insert into app.entry_viewers (entry_id, user_id) values ('{entry}', '{h.Bor}'), ('{entry}', '{h.Eva}')");
        Task<long> SeenAsync(Guid who) => Q.Scalar<long>(h.App, who, "select (select count(*) from app.entry_details) + (select count(*) from app.contact_names() n where n = 'SECRET')");
        Assert.Equal(2L, await SeenAsync(h.Bor));
        Assert.Equal(0L, await SeenAsync(h.Eva)); // never on the account
        await Q.Exec(h.App, h.Ana, $"delete from app.community_members where user_id = '{h.Bor}'");
        Assert.Equal(0L, await SeenAsync(h.Bor)); // not any more
        Assert.Equal(2L, await SeenAsync(h.Ana));
    }

    [Fact]
    public async Task Only_the_author_splits_an_entry_and_nobody_changes_when_it_was_made()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync();
        var entry = await EntryAsync(h, h.Ana, h.AnaAccount);
        await RefusedAsync(h.App, h.Bor, $"insert into app.entry_splits (entry_id, user_id, share_minor) values ('{entry}', '{h.Bor}', 1)");
        await RefusedAsync(h.App, h.Eva, $"insert into app.entry_splits (entry_id, user_id, share_minor) values ('{entry}', '{h.Eva}', 1)");
        await Q.Exec(h.App, h.Ana, $"insert into app.entry_splits (entry_id, user_id, share_minor) values ('{entry}', '{h.Bor}', 500)");
        Assert.Equal(1L, await Q.Scalar<long>(h.App, h.Bor, "select count(*) from app.entry_splits"));
        await Q.Exec(h.App, h.Bor, "update app.entry_splits set share_minor = 1");
        Assert.Equal(500L, await Q.Scalar<long>(h.App, h.Ana, "select share_minor from app.entry_splits"));

        await RefusedAsync(h.App, h.Ana, $"update app.entries set created_at = '2020-01-01' where id = '{entry}'");
        await RefusedAsync(h.App, h.Ana, $"update app.accounts set created_at = '2020-01-01' where id = '{h.AnaAccount}'");
        await RefusedAsync(h.App, h.Ana, $"update app.accounts set community_owned_since = now() where id = '{h.AnaAccount}'");
        await Q.Exec(h.App, h.Ana, $"insert into app.entries (account_id, created_by, kind, occurred_on, amount_minor, currency, created_at) values ('{h.AnaAccount}', '{h.Ana}', 'expense', current_date, 1, 'EUR', '2020-01-01')");
        Assert.Equal(0L, await Q.Scalar<long>(h.Super, null, "select count(*) from app.entries where created_at < now() - interval '1 day'"));
    }

    [Theory]
    [InlineData("account", true)]
    [InlineData("amount_only", false)]
    public async Task A_private_receipt_tells_others_only_that_something_was_bought(string visibility, bool open)
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync();
        var (a, b) = (h.Api.As(h.Ana), h.Api.As(h.Bor));
        var milk = (await a.PostJsonAsync("/api/products", new { name = "Milk", communityId = h.Home })).Id();
        await b.PostJsonAsync("/api/shopping", new { text = "Milk", productId = milk, communityId = h.Home });
        await a.PostJsonAsync("/api/shopping", new { text = "Only mine", productId = milk });

        async Task BuyAsync(HttpClient who, Guid by, string how)
        {
            var entry = await EntryAsync(h, by, h.AnaAccount, how);
            await who.PostJsonAsync($"/api/entries/{entry}/receipt", new { store = "Spar", purchasedOn = "2026-12-20", totalMinor = 999, lines = new[] { new { text = "ALPSKO MLEKO", qty = 1, totalMinor = 999 } } });
        }
        Task<long> MatchedAsync(Guid by) => Q.Scalar<long>(h.Super, null, $"select count(*) from app.receipt_lines l join app.receipts r on r.id = l.receipt_id where l.product_id is not null and r.created_by = '{by}'");
        async Task<bool> DoneAsync(HttpClient who, string text) => (await who.GetJsonAsync("/api/shopping")).EnumerateArray().Single(x => x.GetProperty("text").GetString() == text).GetProperty("done").GetBoolean();

        await BuyAsync(a, h.Ana, visibility);
        var line = await Q.Scalar<long>(h.Super, null, "select max(id) from app.receipt_lines");
        Assert.True((await a.PostAsJsonAsync($"/api/receipt-lines/{line}/match", new { productId = milk })).IsSuccessStatusCode);
        // The others see that it was bought, so that nobody buys it twice, but not where or for how much.
        Assert.True(await DoneAsync(b, "Milk"));
        var seen = (await b.GetJsonAsync("/api/shopping")).GetRawText();
        if (!open) Assert.DoesNotContain("Spar", seen);
        Assert.True(await DoneAsync(a, "Only mine"));
        Assert.Equal(open ? 1L : 0L, await Q.Scalar<long>(h.App, h.Bor, "select count(*) from app.product_aliases"));
        await RefusedAsync(h.App, h.Bor, $"insert into app.product_aliases (product_id, line_text, learned_by) values ('{milk}', 'x', '{h.Ana}')");

        // Ana's next receipt knows it either way, Bor's only what he can see.
        await BuyAsync(a, h.Ana, visibility);
        Assert.Equal(2L, await MatchedAsync(h.Ana));
        await BuyAsync(b, h.Bor, "account");
        Assert.Equal(open ? 1L : 0L, await MatchedAsync(h.Bor));
    }

    [Fact]
    public async Task Names_learned_from_private_receipts_become_private_with_the_upgrade()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync("0029");
        var milk = await Q.Scalar<Guid>(h.App, h.Ana, $"insert into app.products (owner_id, community_id, name) values ('{h.Ana}', '{h.Home}', 'Milk') returning id");
        foreach (var (visibility, text) in new[] { ("amount_only", "PRIVATE"), ("account", "OPEN"), ("amount_only", "BOTH"), ("account", "BOTH") })
        {
            var entry = await EntryAsync(h, h.Ana, h.AnaAccount, visibility);
            await Q.Exec(h.App, h.Ana, $"select app.ingest_receipt('{entry}', 'Spar', current_date, 999, '[{{\"text\":\"{text}\",\"qty\":1,\"totalMinor\":999}}]')");
            await Q.Exec(h.App, h.Ana, $"select app.match_receipt_line((select max(id) from app.receipt_lines), '{milk}')");
        }
        await Q.Exec(h.Super, null, $"insert into app.product_aliases (product_id, line_text) values ('{milk}', 'TYPED')");
        await h.Api.Db.UpgradeAsync();
        const string names = "select string_agg(line_text, ',' order by line_text) from app.product_aliases";
        Assert.Equal("BOTH,OPEN,TYPED", await Q.Scalar<string>(h.App, h.Bor, names));
        Assert.Equal("BOTH,OPEN,PRIVATE,TYPED", await Q.Scalar<string>(h.App, h.Ana, names));
    }

    // ---------- the server's own tables ----------
    [Fact]
    public async Task The_servers_tables_have_rules_of_their_own()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync();
        Assert.Equal(0L, await Q.Scalar<long>(h.Super, null, "select count(*) from pg_class where relnamespace = 'app'::regnamespace and relkind = 'r' and not relrowsecurity"));
        var (worker, admin) = (h.Api.Db.ConnectionString("ctrack_worker"), h.Api.Db.ConnectionString("ctrack_admin"));
        string Line(string kind, string actor) => $"insert into app.audit_log (actor_kind, actor, action) values ('{kind}', '{actor}', 'x')";
        await Q.Exec(h.App, h.Ana, Line("user", h.Ana.ToString()));
        await Q.Exec(h.App, null, Line("system", "backup"));
        await Q.Exec(worker, null, Line("system", "worker"));
        await Q.Exec(admin, null, Line("admin", "root"));
        await RefusedAsync(h.App, h.Ana, Line("user", h.Bor.ToString()));
        await RefusedAsync(h.App, h.Ana, Line("admin", "root"));
        await RefusedAsync(admin, null, Line("user", h.Ana.ToString()));
        Assert.True(await Q.Scalar<long>(admin, null, "select count(*) from app.audit_log") >= 4);

        await Q.Exec(h.App, h.Ana, "insert into app.jobs (kind, payload) values ('barcode.lookup', '{}')");
        await RefusedAsync(h.App, h.Ana, "insert into app.jobs (kind, payload) values ('integration.sync', '{}')");
        Assert.Equal(1L, await Q.Scalar<long>(worker, null, "with u as (update app.jobs set status = 'done' returning 1) select count(*) from u"));
        Assert.Equal(1L, await Q.Scalar<long>(admin, null, "select count(id) from app.jobs"));
        await Q.Exec(worker, null, "insert into app.barcode_cache (barcode, found) values ('12345678', false)");
        Assert.Equal(1L, await Q.Scalar<long>(h.App, h.Ana, "select count(*) from app.barcode_cache"));
    }

    // ---------- the API ----------
    [Theory]
    [InlineData("/ledger?account=1#x", "/ledger?account=1#x")]
    [InlineData("/", "/")]
    [InlineData("/%5Cevil.example", "/%5Cevil.example")] // a path on this site: browsers don't decode it
    [InlineData(null, "/")]
    [InlineData("", "/")]
    [InlineData("ledger", "/")]
    [InlineData("~/ledger", "/")]
    [InlineData("//evil.example", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData("\\/evil.example", "/")]
    [InlineData("/\t/evil.example", "/")]
    [InlineData("/\n/evil.example", "/")]
    [InlineData("/a\r\nSet-Cookie: x=1", "/")]
    [InlineData("https://evil.example", "/")]
    [InlineData("javascript:alert(1)", "/")]
    [InlineData(" //evil.example", "/")]
    public void Signing_in_leads_only_to_this_site(string? asked, string target) => Assert.Equal(target, SignIn.LocalAddress(asked));

    [Fact]
    public async Task Texts_and_requests_have_a_limit()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync();
        var a = h.Api.As(h.Ana);
        async Task TooLongAsync(string url, object body)
        {
            var answer = await a.PostAsJsonAsync(url, body);
            Assert.Equal((HttpStatusCode.BadRequest, "\"The text is too long\""), (answer.StatusCode, await answer.Content.ReadAsStringAsync()));
        }
        var name = new string('x', 2000);
        foreach (var path in new[] { "accounts", "categories", "payees", "locations", "location-types", "items", "products", "communities" }) await TooLongAsync($"/api/{path}", new { name });
        await TooLongAsync("/api/items", new { name = "x", notes = new string('x', 10_001) });
        await TooLongAsync("/api/shopping", new { text = name });
        await TooLongAsync("/api/entries", new { accountId = h.AnaAccount, kind = "expense", occurredOn = "2026-12-20", amountMinor = 1, note = new string('x', 10_001) });
        await TooLongAsync("/api/entries", new { accountId = h.AnaAccount, kind = "expense", occurredOn = "2026-12-20", amountMinor = 1, tags = Enumerable.Repeat("x", 101) });
        Assert.True((await a.PostAsJsonAsync("/api/entries", new { accountId = h.AnaAccount, kind = "expense", occurredOn = "2026-12-20", amountMinor = 1, note = new string('x', 10_000), tags = new[] { "a", "b" } })).IsSuccessStatusCode);

        // With its length said, as browsers do. Without it Kestrel stops reading, which only the end-to-end tests have (web/attack).
        static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await a.PostAsync("/api/payees", Json(new { name = new string('x', 1 << 20) }))).StatusCode);
        // The text of a PDF may be larger: here only the document is missing.
        Assert.Equal(HttpStatusCode.NotFound, (await a.PutAsync($"/api/document-versions/{Guid.NewGuid()}/text", Json(new { text = new string('x', 990_000) + new string('č', 10_000) }))).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await a.PutAsync($"/api/document-versions/{Guid.NewGuid()}/text", Json(new { text = new string('x', 4_100_000) }))).StatusCode);
    }

    private Dictionary<string, string?> Files(string? searchMegabytes = null) => new()
    {
        ["Files:Path"] = _dir, ["Files:Key"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), ["Files:SearchMegabytes"] = searchMegabytes,
    };

    private static async Task<JsonElement> StoreAsync(HttpClient c, string name, string text)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/documents") { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(text)) };
        request.Headers.Add(DocumentEndpoints.NameHeader, name);
        return await (await c.SendAsync(request)).JsonAsync();
    }

    [Fact]
    public async Task A_search_says_when_it_did_not_look_everywhere()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync(settings: Files("0.005")); // about 5000 characters
        await Q.Exec(h.Super, null, "update app.file_settings set accepted_without_backup = true");
        var a = h.Api.As(h.Ana);
        static string Text() => "needle " + Convert.ToHexString(RandomNumberGenerator.GetBytes(3000));
        await StoreAsync(a, "old.txt", Text());
        async Task<(int Found, bool Complete)> SearchAsync()
        {
            var answer = await a.PostAsJsonAsync("/api/documents/search", new { text = "needle" });
            return ((await answer.JsonAsync()).GetArrayLength(), !answer.Headers.Contains(DocumentEndpoints.IncompleteHeader));
        }
        Assert.Equal((1, true), await SearchAsync());
        await StoreAsync(a, "new.txt", Text());
        Assert.Equal((1, false), await SearchAsync());
        // Several at the same moment take turns, and each gets its answer.
        Assert.All(await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => SearchAsync())), x => Assert.Equal((1, false), x));
        // The words found in a file count as space.
        Assert.True((await a.GetJsonAsync("/api/documents/status")).GetProperty("usedBytes").GetInt64() > 2 * (6007 + 2500));
    }

    [Fact]
    public async Task A_barcode_somebody_asked_about_before_looks_like_a_new_one()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync(settings: new Dictionary<string, string?> { ["Barcodes:FirstAnswerSeconds"] = "1" });
        await Q.Exec(h.Super, null, "insert into app.barcode_cache (barcode, found, name) values ('3838800012345', true, 'Milk')");
        var a = h.Api.As(h.Ana);
        async Task<(bool Pending, JsonValueKind Lookup)> AskAsync(string code)
        {
            var x = await a.PostJsonAsync("/api/barcodes", new { code });
            return (x.GetProperty("pending").GetBoolean(), x.GetProperty("lookup").ValueKind);
        }
        Assert.Equal((true, JsonValueKind.Null), await AskAsync("3838800012345"));
        Assert.Equal((true, JsonValueKind.Null), await AskAsync("12345678"));
        await Task.Delay(1100);
        Assert.Equal((false, JsonValueKind.Object), await AskAsync("3838800012345"));
        Assert.Equal((true, JsonValueKind.Null), await AskAsync("12345678"));
        Assert.Equal(1L, await Q.Scalar<long>(h.Super, null, "select count(*) from app.jobs where kind = 'barcode.lookup'"));
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/api/barcodes", new { code = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync("/api/barcodes/3838800012345")).StatusCode);
    }
}
