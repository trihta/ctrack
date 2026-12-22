using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ctrack.Core;
using Ctrack.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>
/// Every balance and total is a claim. These tests check them against a calculation of their own, after random changes, changes
/// at the same moment, repeats and interruptions (SECURITY_REVIEW_2026-12-22.md, "Financial correctness").
/// </summary>
public class LedgerIntegrityTests
{
    private sealed record Row(Guid Id, int Account, int? To, string Kind, DateOnly On, long Amount);

    /// <summary>Hundreds of random entries, transfers, edits and deletions; then every figure the app shows is worked out separately.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(20261222)]
    public async Task Balances_and_totals_match_an_independent_calculation_after_random_changes(int seed)
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync(), new Dictionary<string, string?> { ["RateLimit:RequestsPerMinute"] = "100000" });
        var c = api.As(await api.UserAsync("ana"));
        var random = new Random(seed);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var opening = new long[] { 0, 123_456, -9_420_000, 1 };
        var accounts = new Guid[opening.Length];
        for (var i = 0; i < accounts.Length; i++)
            accounts[i] = (await c.PostJsonAsync("/api/accounts", new { name = $"Account {i}", currency = "EUR", openingMinor = opening[i], type = i == 2 ? "loan" : "checking" })).Id();

        var model = new List<Row>();
        // Amounts from one cent to far beyond what a 32-bit number or a floating-point sum would keep exact.
        long Amount() => random.Next(5) switch { 0 => 1, 1 => random.NextInt64(1, 100), 2 => random.NextInt64(1, 9_000_000_000_000), _ => random.NextInt64(1, 1_000_000) };
        DateOnly Day() => today.AddDays(-random.Next(0, 150));

        for (var step = 0; step < 400; step++)
        {
            if (model.Count == 0 || random.Next(10) < 6)
            {
                var from = random.Next(accounts.Length);
                var kind = new[] { "expense", "income", "transfer" }[random.Next(3)];
                int? to = kind == "transfer" ? (from + 1 + random.Next(accounts.Length - 1)) % accounts.Length : null;
                var (on, amount) = (Day(), Amount());
                var id = (await c.PostJsonAsync("/api/entries", new { accountId = accounts[from], toAccountId = to is { } t ? accounts[t] : (Guid?)null, kind, occurredOn = on, amountMinor = amount })).Id();
                model.Add(new Row(id, from, to, kind, on, amount));
            }
            else if (random.Next(3) > 0)
            {
                var i = random.Next(model.Count);
                var changed = model[i] with { On = Day(), Amount = Amount() };
                Assert.Equal(HttpStatusCode.NoContent, (await c.PutAsJsonAsync($"/api/entries/{changed.Id}", new { occurredOn = changed.On, amountMinor = changed.Amount })).StatusCode);
                model[i] = changed;
            }
            else
            {
                var i = random.Next(model.Count);
                Assert.Equal(HttpStatusCode.NoContent, (await c.DeleteAsync($"/api/entries/{model[i].Id}")).StatusCode);
                model.RemoveAt(i);
            }
            if (step % 100 == 99) await CheckAsync();
        }

        async Task CheckAsync()
        {
            long Balance(int a, DateOnly? before = null) => opening[a] + model.Where(r => before is null || r.On < before).Sum(r =>
                (r.Account == a ? r.Kind == "income" ? r.Amount : -r.Amount : 0) + (r.To == a ? r.Amount : 0));

            var shown = (await c.GetJsonAsync("/api/accounts")).EnumerateArray().ToDictionary(x => x.Id(), x => x.GetProperty("balanceMinor").GetInt64());
            for (var a = 0; a < accounts.Length; a++) Assert.Equal(Balance(a), shown[accounts[a]]);

            // Every month: what was there before, plus what the ledger lists, is what is there after.
            for (var a = 0; a < accounts.Length; a++)
                for (var m = 0; m <= 5; m++)
                {
                    var month = new DateOnly(today.Year, today.Month, 1).AddMonths(-m);
                    async Task<long> ClosingAsync(DateOnly of) =>
                        (await c.GetJsonAsync($"/api/accounts/{accounts[a]}/balance?month={of:yyyy-MM}")).GetProperty("closingMinor").GetInt64();
                    var closing = await ClosingAsync(month);
                    Assert.Equal(Balance(a, month.AddMonths(1)), closing);
                    var listed = (await c.GetJsonAsync($"/api/accounts/{accounts[a]}/entries?month={month:yyyy-MM}")).EnumerateArray().Sum(e =>
                        e.GetProperty("amountMinor").GetInt64() * (e.GetProperty("kind").GetString() == "income" || e.GetProperty("accountId").GetGuid() != accounts[a] ? 1 : -1));
                    Assert.Equal(closing, await ClosingAsync(month.AddMonths(-1)) + listed);
                }

            // Transfers move money and never make or lose any.
            var worth = await c.GetJsonAsync("/api/networth");
            var total = opening.Sum() + model.Sum(r => r.Kind switch { "income" => r.Amount, "expense" => -r.Amount, _ => 0 });
            Assert.Equal(total, worth.GetProperty("accountsMinor").GetInt64());
            Assert.Equal(total, worth.GetProperty("netWorthMinor").GetInt64());
            Assert.Equal(total, shown.Values.Sum());

            foreach (var m in (await c.GetJsonAsync("/api/reports/cashflow?months=6")).EnumerateArray())
            {
                var rows = model.Where(r => r.On.ToString("yyyy-MM") == m.GetProperty("month").GetString()).ToList();
                Assert.Equal(rows.Where(r => r.Kind == "income").Sum(r => r.Amount), m.GetProperty("incomeMinor").GetInt64());
                Assert.Equal(rows.Where(r => r.Kind == "expense").Sum(r => r.Amount), m.GetProperty("expenseMinor").GetInt64());
            }
        }
    }

    [Fact]
    public async Task Money_never_changes_currency_on_the_way()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var c = api.As(await api.UserAsync("ana"));
        var euros = (await c.PostJsonAsync("/api/accounts", new { name = "Euros", currency = "EUR", openingMinor = 1000 })).Id();
        var dollars = (await c.PostJsonAsync("/api/accounts", new { name = "Dollars", currency = "USD", openingMinor = 1000 })).Id();

        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/entries", new { accountId = euros, kind = "income", occurredOn = "2026-12-01", amountMinor = 100, currency = "USD" })).StatusCode);
        var transfer = await c.PostAsJsonAsync("/api/entries", new { accountId = euros, toAccountId = dollars, kind = "transfer", occurredOn = "2026-12-01", amountMinor = 100 });
        Assert.Equal(HttpStatusCode.BadRequest, transfer.StatusCode);
        Assert.Contains("different currencies", await transfer.Content.ReadAsStringAsync());

        // A loan in another currency can't be paid off either; the bill then stays due.
        var plan = (await c.PostJsonAsync("/api/planned", new { name = "Loan", nextDue = "2027-01-31", expectedMinor = 100, intervalUnit = "month", toAccountId = dollars })).Id();
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync($"/api/planned/{plan}/pay", new { dueOn = "2027-01-31", accountId = euros, paidOn = "2027-01-31", amountMinor = 100 })).StatusCode);
        Assert.Equal("2027-01-31", (await c.GetJsonAsync("/api/planned")).EnumerateArray().Single().GetProperty("nextDue").GetString());

        await c.PostJsonAsync("/api/entries", new { accountId = euros, kind = "income", occurredOn = "2026-12-01", amountMinor = 100 });
        await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(api.Db.ConnectionString("super"), null, $"update app.accounts set currency = 'CHF' where id = '{euros}'"));
        var balances = (await c.GetJsonAsync("/api/accounts")).EnumerateArray().ToDictionary(x => x.Id(), x => x.GetProperty("balanceMinor").GetInt64());
        Assert.Equal(1100, balances[euros]);
        Assert.Equal(1000, balances[dollars]);
    }

    [Theory]
    [InlineData("2027-01-31", "month", 1, "2027-02-28 2027-03-31 2027-04-30 2027-05-31")]
    [InlineData("2027-12-30", "month", 1, "2028-01-30 2028-02-29 2028-03-30")]
    [InlineData("2026-11-30", "month", 3, "2027-02-28 2027-05-30 2027-08-30")]
    [InlineData("2028-02-29", "year", 1, "2029-02-28 2030-02-28 2031-02-28 2032-02-29")]
    [InlineData("2026-12-25", "week", 2, "2027-01-08 2027-01-22")]
    public async Task Bills_keep_their_day_of_the_month(string first, string unit, int count, string then)
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var c = api.As(await api.UserAsync("ana"));
        var account = (await c.PostJsonAsync("/api/accounts", new { name = "Everyday" })).Id();
        var plan = (await c.PostJsonAsync("/api/planned", new { name = "Bill", nextDue = first, expectedMinor = 100, intervalUnit = unit, intervalCount = count })).Id();
        var due = first;
        foreach (var next in then.Split(' '))
        {
            var paid = await c.PostJsonAsync($"/api/planned/{plan}/pay", new { dueOn = due, accountId = account, paidOn = due, amountMinor = 100 });
            Assert.Equal(next, paid.GetProperty("nextDue").GetString());
            // Saving the form without a change doesn't make the short month's day the new one.
            Assert.Equal(HttpStatusCode.NoContent, (await c.PutAsJsonAsync($"/api/planned/{plan}", new { name = "Bill", nextDue = next, expectedMinor = 100, intervalUnit = unit, intervalCount = count })).StatusCode);
            due = next;
        }
    }

    [Fact]
    public async Task Changes_at_the_same_moment_and_repeats_count_once()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var (a, l) = (api.As(ana), api.As(luka));
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Everyday" })).Id();
        await a.PostJsonAsync($"/api/accounts/{account}/members", new { email = "luka@example.com", role = "contributor" });
        async Task<long> BalanceAsync() => (await a.GetJsonAsync("/api/accounts")).EnumerateArray().Single().GetProperty("balanceMinor").GetInt64();

        // The same entry sent again and again, also at once: saved once, and every answer is the same.
        var id = Guid.NewGuid();
        object entry = new { id, accountId = account, kind = "expense", occurredOn = "2026-12-01", amountMinor = 700 };
        foreach (var answer in await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => a.PostJsonAsync("/api/entries", entry)))) Assert.Equal(id, answer.Id());
        Assert.Equal(-700, await BalanceAsync());
        // Another entry under the same id isn't dropped in silence.
        Assert.Equal(HttpStatusCode.Conflict, (await a.PostAsJsonAsync("/api/entries", new { id, accountId = account, kind = "expense", occurredOn = "2026-12-01", amountMinor = 701 })).StatusCode);
        // Somebody else can't use the id to learn of the entry or to change it.
        Assert.Equal(HttpStatusCode.NotFound, (await l.PostAsJsonAsync("/api/entries", entry)).StatusCode);

        // Many different ones at once, from two people: none is lost.
        await Task.WhenAll(Enumerable.Range(1, 40).Select(i => (i % 2 == 0 ? a : l).PostJsonAsync("/api/entries",
            new { accountId = account, kind = i % 4 == 0 ? "income" : "expense", occurredOn = "2026-12-02", amountMinor = i })));
        var expected = -700 + Enumerable.Range(1, 40).Sum(i => i % 4 == 0 ? i : -i);
        Assert.Equal(expected, await BalanceAsync());

        // One bill, paid by two people at the same moment: one entry.
        var plan = (await a.PostJsonAsync("/api/planned", new { name = "Rent", nextDue = "2027-01-31", expectedMinor = 1000, intervalUnit = "month" })).Id();
        var pays = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => a.PostAsJsonAsync($"/api/planned/{plan}/pay", new { dueOn = "2027-01-31", accountId = account, paidOn = "2027-01-30", amountMinor = 1000 })));
        Assert.Single(pays, p => p.StatusCode == HttpStatusCode.OK);
        Assert.Equal(5, pays.Count(p => p.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(expected - 1000, await BalanceAsync());

        // Deleted and changed at once: it is either gone or changed, never half of both.
        var deletes = await Task.WhenAll(a.DeleteAsync($"/api/entries/{id}"), a.PutAsJsonAsync($"/api/entries/{id}", new { occurredOn = "2026-12-01", amountMinor = 900 }));
        Assert.Equal(HttpStatusCode.NoContent, deletes[0].StatusCode);
        Assert.Contains(deletes[1].StatusCode, new[] { HttpStatusCode.NoContent, HttpStatusCode.NotFound });
        Assert.Equal(expected - 1000 + 700, await BalanceAsync());
    }

    /// <summary>The connection dies in the middle of a payment: nothing of it is left, and it can be done again.</summary>
    [Fact]
    public async Task An_interrupted_change_leaves_nothing_behind()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var ana = await api.UserAsync("ana");
        var c = api.As(ana);
        var account = (await c.PostJsonAsync("/api/accounts", new { name = "Everyday" })).Id();
        var plan = (await c.PostJsonAsync("/api/planned", new { name = "Rent", nextDue = "2027-01-31", expectedMinor = 1000, intervalUnit = "month" })).Id();

        await using (var data = NpgsqlDataSource.Create(api.Db.ConnectionString("ctrack_app")))
            await Assert.ThrowsAnyAsync<NpgsqlException>(() => new Db(data).AsUserAsync(ana, async (conn, tx) =>
            {
                await using (var pay = new NpgsqlCommand($"""
                    insert into app.entries (account_id, created_by, kind, occurred_on, amount_minor, currency) values ('{account}', '{ana}', 'expense', '2027-01-31', 1000, 'EUR');
                    select app.advance_recurring('{plan}');
                    """, conn, tx)) await pay.ExecuteNonQueryAsync();
                await Q.Exec(api.Db.ConnectionString("super"), null, $"select pg_terminate_backend({conn.ProcessID})");
                await using var next = new NpgsqlCommand("select 1", conn, tx);
                await next.ExecuteScalarAsync();
                return true;
            }));

        Assert.Equal(0, (await c.GetJsonAsync("/api/accounts")).EnumerateArray().Single().GetProperty("balanceMinor").GetInt64());
        Assert.Equal("2027-01-31", (await c.GetJsonAsync("/api/planned")).EnumerateArray().Single().GetProperty("nextDue").GetString());
        await c.PostJsonAsync($"/api/planned/{plan}/pay", new { dueOn = "2027-01-31", accountId = account, paidOn = "2027-01-31", amountMinor = 1000 });
        Assert.Equal(-1000, (await c.GetJsonAsync("/api/accounts")).EnumerateArray().Single().GetProperty("balanceMinor").GetInt64());
    }

    private sealed class FakeBank(params StagedTransaction[] list) : IIntegrationProvider
    {
        public string Id => "fake";
        public Task<FetchResult> FetchAsync(IntegrationContext context, CancellationToken ct) => Task.FromResult(new FetchResult(list));
    }

    /// <summary>Bank imports overlap and are repeated: every transaction is posted once, and none in a foreign currency.</summary>
    [Fact]
    public async Task Imports_can_be_repeated_without_posting_twice()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var ana = await api.UserAsync("ana");
        var c = api.As(ana);
        var account = (await c.PostJsonAsync("/api/accounts", new { name = "Everyday" })).Id();
        var connection = await Q.Scalar<Guid>(api.Db.ConnectionString("super"), null, $"""
            insert into app.integration_connections (user_id, account_id, provider, status) values ('{ana}', '{account}', 'fake', 'active') returning id
            """);
        var day = new DateOnly(2026, 12, 1);
        StagedTransaction[] first = [new("t1", day, 500, "expense", "EUR", "Shop", null), new("t2", day, 2000, "income", "EUR", "Work", null)];
        StagedTransaction[] second = [.. first, new("t3", day, 30, "expense", "EUR", "Shop", null), new("t4", day, 999, "expense", "USD", "Abroad", null)];

        await using var worker = NpgsqlDataSource.Create(api.Db.ConnectionString("ctrack_worker"));
        var payload = JsonSerializer.SerializeToElement(new { connectionId = connection });
        Task SyncAsync(StagedTransaction[] list) => new IntegrationSyncJob(worker, new Db(worker), [new FakeBank(list)],
            new CredentialProtector(new ConfigurationBuilder().Build()), NullLogger<IntegrationSyncJob>.Instance).HandleAsync(payload, CancellationToken.None);
        async Task<long> BalanceAsync() => (await c.GetJsonAsync("/api/accounts")).EnumerateArray().Single().GetProperty("balanceMinor").GetInt64();

        await SyncAsync(first);
        Assert.Equal(1500, await BalanceAsync());
        await SyncAsync(first);
        await SyncAsync(second);
        await SyncAsync(second);
        Assert.Equal(1470, await BalanceAsync());
        Assert.Equal("error", await Q.Scalar<string>(api.Db.ConnectionString("super"), null, "select status from app.import_staging where external_id = 't4'"));
    }
}
