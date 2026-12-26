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
    private sealed record Row(Guid Id, int Account, int? To, string Kind, DateOnly On, long Amount, long? Arrived = null);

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
        // Two currencies besides the euro. Their rates change every week of the period, with days between that have none.
        string[] currency = ["EUR", "USD", "EUR", "CHF"];
        var rates = new List<(string Currency, DateOnly On, decimal PerEuro)>();
        for (var day = today.AddDays(-160); day <= today; day = day.AddDays(7))
            foreach (var x in new[] { "USD", "CHF" }) rates.Add((x, day, Math.Round(0.8m + (decimal)random.NextDouble() * 0.6m, 4)));
        await Q.Exec(api.Db.ConnectionString("super"), null, "insert into app.exchange_rates (currency, on_date, per_euro) values "
            + string.Join(",", rates.Select(r => FormattableString.Invariant($"('{r.Currency}', '{r.On:yyyy-MM-dd}', {r.PerEuro})"))));
        decimal Euros(decimal amount, string from, DateOnly on) => from == "EUR" ? amount : amount / rates.Where(r => r.Currency == from && r.On <= on).MaxBy(r => r.On).PerEuro;
        long Round(decimal x) => (long)Math.Round(x, MidpointRounding.AwayFromZero);
        var accounts = new Guid[opening.Length];
        for (var i = 0; i < accounts.Length; i++)
            accounts[i] = (await c.PostJsonAsync("/api/accounts", new { name = $"Account {i}", currency = currency[i], openingMinor = opening[i], type = i == 2 ? "loan" : "checking" })).Id();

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
                long? arrived = to is { } other && currency[other] != currency[from] ? Amount() : null;
                var id = (await c.PostJsonAsync("/api/entries", new { accountId = accounts[from], toAccountId = to is { } t ? accounts[t] : (Guid?)null, kind, occurredOn = on, amountMinor = amount, toAmountMinor = arrived })).Id();
                model.Add(new Row(id, from, to, kind, on, amount, arrived));
            }
            else if (random.Next(3) > 0)
            {
                var i = random.Next(model.Count);
                var changed = model[i] with { On = Day(), Amount = Amount(), Arrived = model[i].Arrived is null ? null : Amount() };
                Assert.Equal(HttpStatusCode.NoContent, (await c.PutAsJsonAsync($"/api/entries/{changed.Id}", new { occurredOn = changed.On, amountMinor = changed.Amount, toAmountMinor = changed.Arrived })).StatusCode);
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
                (r.Account == a ? r.Kind == "income" ? r.Amount : -r.Amount : 0) + (r.To == a ? r.Arrived ?? r.Amount : 0));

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
                        (e.GetProperty("accountId").GetGuid() != accounts[a] && e.GetProperty("toAmountMinor").ValueKind == JsonValueKind.Number ? e.GetProperty("toAmountMinor") : e.GetProperty("amountMinor")).GetInt64() * (e.GetProperty("kind").GetString() == "income" || e.GetProperty("accountId").GetGuid() != accounts[a] ? 1 : -1));
                    Assert.Equal(closing, await ClosingAsync(month.AddMonths(-1)) + listed);
                }

            // What there is now, at the newest rate, rounded once.
            var worth = await c.GetJsonAsync("/api/networth");
            var total = Round(Enumerable.Range(0, accounts.Length).Sum(a => Euros(Balance(a), currency[a], today)));
            Assert.Equal(total, worth.GetProperty("accountsMinor").GetInt64());
            Assert.Equal(total, worth.GetProperty("netWorthMinor").GetInt64());
            Assert.Empty(worth.GetProperty("others").EnumerateArray());
            // Within one currency, transfers move money and never make or lose any.
            foreach (var x in currency.Distinct())
                Assert.Equal(
                    Enumerable.Range(0, accounts.Length).Where(a => currency[a] == x).Sum(a => opening[a]) + model.Sum(r =>
                        (currency[r.Account] == x ? r.Kind == "income" ? r.Amount : -r.Amount : 0) + (r.To is { } to && currency[to] == x ? r.Arrived ?? r.Amount : 0)),
                    Enumerable.Range(0, accounts.Length).Where(a => currency[a] == x).Sum(a => shown[accounts[a]]));

            foreach (var m in (await c.GetJsonAsync("/api/reports/cashflow?months=6")).EnumerateArray())
            {
                var rows = model.Where(r => r.On.ToString("yyyy-MM") == m.GetProperty("month").GetString()).ToList();
                // Income and spending at the rate of their own day.
                Assert.Equal(Round(rows.Where(r => r.Kind == "income").Sum(r => Euros(r.Amount, currency[r.Account], r.On))), m.GetProperty("incomeMinor").GetInt64());
                Assert.Equal(Round(rows.Where(r => r.Kind == "expense").Sum(r => Euros(r.Amount, currency[r.Account], r.On))), m.GetProperty("expenseMinor").GetInt64());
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
        Assert.Contains("the amount received in USD", await transfer.Content.ReadAsStringAsync());
        // Within one currency there is no second amount that could disagree.
        var more = (await c.PostJsonAsync("/api/accounts", new { name = "More euros", currency = "EUR" })).Id();
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/entries", new { accountId = euros, toAccountId = more, kind = "transfer", occurredOn = "2026-12-01", amountMinor = 100, toAmountMinor = 99 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/entries", new { accountId = euros, kind = "expense", occurredOn = "2026-12-01", amountMinor = 100, toAmountMinor = 100 })).StatusCode);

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
        var pays = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => a.PostAsJsonAsync($"/api/planned/{plan}/pay", new { dueOn = "2027-01-31", accountId = account, paidOn = "2026-12-01", amountMinor = 1000 })));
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
        await c.PostJsonAsync($"/api/planned/{plan}/pay", new { dueOn = "2027-01-31", accountId = account, paidOn = "2026-12-01", amountMinor = 1000 });
        Assert.Equal(-1000, (await c.GetJsonAsync("/api/accounts")).EnumerateArray().Single().GetProperty("balanceMinor").GetInt64());
    }

    private sealed class FakeBank(params StagedTransaction[] list) : IIntegrationProvider
    {
        public string Id => "fake";
        public Task<FetchResult> FetchAsync(IntegrationContext context, CancellationToken ct) => Task.FromResult(new FetchResult(list));
    }

    /// <summary>Bank imports overlap and are repeated: every transaction is posted once, and one in a foreign currency waits for its owner.</summary>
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
        Assert.Equal("ask currency", await Q.Scalar<string>(api.Db.ConnectionString("super"), null, "select status || ' ' || reason from app.import_staging where external_id = 't4'"));
    }

    [Fact]
    public async Task A_transfer_between_currencies_keeps_what_left_and_what_arrived()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var (a, l) = (api.As(ana), api.As(luka));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await Q.Exec(api.Db.ConnectionString("super"), null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{luka}', 'admin')");
        var euros = (await a.PostJsonAsync("/api/accounts", new { name = "Euros", currency = "EUR" })).Id();
        var dollars = (await l.PostJsonAsync("/api/accounts", new { name = "Dollars", currency = "USD" })).Id();
        await l.PostJsonAsync($"/api/accounts/{dollars}/members", new { email = "ana@example.com", role = "contributor" });

        var id = Guid.NewGuid();
        object Sent(long arrived) => new { id, accountId = euros, toAccountId = dollars, kind = "transfer", occurredOn = "2026-12-01", amountMinor = 10_000, toAmountMinor = arrived };
        await a.PostJsonAsync("/api/entries", Sent(11_111));
        await a.PostJsonAsync("/api/entries", Sent(11_111)); // sent again after a lost connection
        Assert.Equal(HttpStatusCode.Conflict, (await a.PostAsJsonAsync("/api/entries", Sent(11_112))).StatusCode);
        async Task<long> BalanceAsync(HttpClient c, Guid account) => (await c.GetJsonAsync("/api/accounts")).EnumerateArray().Single(x => x.Id() == account).GetProperty("balanceMinor").GetInt64();
        Assert.Equal((-10_000, 11_111), (await BalanceAsync(a, euros), await BalanceAsync(l, dollars)));

        // Changing it needs both amounts.
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PutAsJsonAsync($"/api/entries/{id}", new { occurredOn = "2026-12-01", amountMinor = 9_000 })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/entries/{id}", new { occurredOn = "2026-12-01", amountMinor = 9_000, toAmountMinor = 10_005 })).StatusCode);
        Assert.Equal((-9_000, 10_005), (await BalanceAsync(a, euros), await BalanceAsync(l, dollars)));

        // The euro account becomes the community's and is deleted with it: what arrived stays, in dollars.
        await a.PostAsJsonAsync($"/api/communities/{home}/hand-over", new { kind = "account", recordId = euros });
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/communities/{home}?withEverything=true")).StatusCode);
        Assert.Equal(10_005, await BalanceAsync(l, dollars));
        Assert.Equal("income USD 10005", await Q.Scalar<string>(api.Db.ConnectionString("super"), null, $"select kind || ' ' || currency || ' ' || amount_minor from app.entries where id = '{id}'"));
    }

    private sealed class FakeEcb(string csv) : HttpMessageHandler
    {
        public string Csv { get; set; } = csv;
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var file = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(file, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            using (var w = new StreamWriter(zip.CreateEntry("eurofxref-hist.csv").Open())) w.Write(Csv);
            var answer = new HttpResponseMessage(Status) { Content = new ByteArrayContent(file.ToArray()) };
            answer.Content.Headers.LastModified = new DateTimeOffset(2026, 12, 22, 15, 0, 0, TimeSpan.Zero);
            return Task.FromResult(answer);
        }
    }

    private sealed class FakeFrankfurter : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        public Func<string, string> Answer { get; set; } = _ => "[]";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Answer(Asked[^1]), System.Text.Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task Other_banks_rates_fill_what_the_central_bank_leaves_out_and_never_replace_its_own()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        var super = db.ConnectionString("super");
        await using var worker = NpgsqlDataSource.Create(db.ConnectionString("ctrack_worker"));
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var day = today.ToString("yyyy-MM-dd");
        string Row(string on, string quote, string rate) => $$"""{"date":"{{on}}","base":"EUR","quote":"{{quote}}","rate":{{rate}}}""";
        var far = new FakeFrankfurter { Answer = url => url.Contains($"to={today:yyyy-MM-dd}", StringComparison.Ordinal)
            ? $"[{Row(day, "AED", "3.93")},{Row(day, "USD", "9.99")},{Row(day, "RUB", "95.5")},{Row(day, "XAU", "0.0003")},{Row(day, "AMD", "-1")},{Row("2099-01-01", "AED", "1")}]" : $"[{Row(url[(url.IndexOf("from=", StringComparison.Ordinal) + 5)..][..10], "AED", "4.1")}]" };
        var loader = new MoreRates(worker, new HttpClient(far), "https://rates.example/", NullLogger<MoreRates>.Instance);
        // Not before the bank's own are there.
        Assert.Null(await loader.RunOnceAsync(default));
        Assert.Empty(far.Asked);
        await Q.Exec(super, null, $"insert into app.exchange_rates (currency, on_date, per_euro) values ('USD', '{day}', 1.07), ('RUB', '2022-03-01', 117.2)");

        // Six calendar years at first, and nothing says which currencies are used here.
        Assert.Equal(5 + 2, await loader.RunOnceAsync(default));
        Assert.Equal(6, far.Asked.Count);
        Assert.All(far.Asked, url => Assert.StartsWith("https://rates.example/v2/rates?base=EUR&from=", url));
        Assert.Equal("AED 3.93 frankfurter, RUB 95.5 frankfurter, USD 1.07 ecb", await Q.Scalar<string>(super, null,
            $"select string_agg(currency || ' ' || per_euro || ' ' || source, ', ' order by currency) from app.exchange_rates where on_date = '{day}'"));
        // Then only the last days, and a corrected one replaces the old one.
        far.Answer = _ => $"[{Row(day, "AED", "3.95")}]";
        Assert.Equal(1, await loader.RunOnceAsync(default));
        Assert.Contains($"from={today.AddDays(-7):yyyy-MM-dd}", far.Asked[^1]);
        foreach (var broken in new[] { "[]", "<html>", "{}" })
        {
            far.Answer = _ => broken;
            await Assert.ThrowsAnyAsync<Exception>(() => loader.RunOnceAsync(default));
        }
    }

    [Fact]
    public async Task Rates_are_loaded_once_and_used_for_their_day()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var c = api.As(await api.UserAsync("ana"));
        var super = api.Db.ConnectionString("super");
        // SIT isn't a currency of Talerino any more; RUB stopped in 2022; the 5th and 6th were a weekend.
        var ecb = new FakeEcb("Date,USD,SIT,RUB,CHF,\n2026-12-07,1.2500,N/A,N/A,0.9000,\n2026-12-04,1.2000,239.64,N/A,N/A,\n2022-03-01,1.1162,N/A,117.2010,1.0247,\n");
        await using var worker = NpgsqlDataSource.Create(api.Db.ConnectionString("ctrack_worker"));
        var loader = new ExchangeRates(worker, new HttpClient(ecb), NullLogger<ExchangeRates>.Instance);
        Assert.Equal(6, await loader.RunOnceAsync(default));
        Assert.Equal(0, await loader.RunOnceAsync(default));
        Assert.NotNull(ecb.Requests[1].Headers.IfModifiedSince);
        // A corrected rate replaces the old one. A broken file changes nothing.
        ecb.Csv = "Date,USD,\n2026-12-07,1.2600,\n";
        Assert.Equal(1, await loader.RunOnceAsync(default));
        foreach (var broken in new[] { "<html>Maintenance</html>", "Date,USD\n2026-12-08,abc\n", "Date,USD\n08.12.2026,1.3\n", "Date,USD\n2026-12-08,1.3\n2026-12-09,-1\n", "Date,USD,CHF\n2026-12-07,1.3\n", "Date,USD\n2026-12-07,1.3\n2026-12-04,130\n", "Date,USD\n2099-01-01,1.3\n",  "Date,USD\n" })
        {
            ecb.Csv = broken;
            await Assert.ThrowsAsync<InvalidDataException>(() => loader.RunOnceAsync(default));
        }
        Assert.Equal(6, await Q.Scalar<long>(super, null, "select count(*) from app.exchange_rates"));

        async Task<(decimal, string?)> RateAsync(string from, string to, string on)
        {
            var r = await c.GetJsonAsync($"/api/rates?from={from}&to={to}&on={on}");
            return (Math.Round(r.GetProperty("rate").GetDecimal(), 6), r.GetProperty("on").GetString());
        }
        Assert.Equal((1.2m, "2026-12-04"), await RateAsync("EUR", "USD", "2026-12-06")); // the weekend: Friday's
        Assert.Equal((0.833333m, "2026-12-04"), await RateAsync("USD", "EUR", "2026-12-04"));
        Assert.Equal((1.4m, "2026-12-07"), await RateAsync("CHF", "USD", "2026-12-20")); // through the euro
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/api/rates?from=EUR&to=USD&on=2020-01-01")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/api/rates?from=EUR&to=ALL&on=2026-12-07")).StatusCode);

        // Totals: converted, old ones named, and what has no rate stays apart.
        foreach (var (currency, amount) in new[] { ("EUR", 1000), ("USD", 1260), ("RUB", 1_172_010), ("ALL", 500) })
            await c.PostJsonAsync("/api/accounts", new { name = currency, currency, openingMinor = amount });
        var worth = await c.GetJsonAsync("/api/networth");
        Assert.Equal(1000 + 1000 + 10_000, worth.GetProperty("netWorthMinor").GetInt64());
        Assert.Equal("ALL", Assert.Single(worth.GetProperty("others").EnumerateArray()).GetProperty("currency").GetString());
        var old = worth.GetProperty("converted").EnumerateArray().ToDictionary(x => x.GetProperty("currency").GetString()!, x => x.GetProperty("rateOn").GetString());
        Assert.Equal("2022-03-01", old["RUB"]);
        Assert.True(worth.GetProperty("converted").EnumerateArray().Single(x => x.GetProperty("currency").GetString() == "RUB").GetProperty("old").GetBoolean());

        // Spending in a currency whose rate stopped years ago is converted, and said so.
        var rubles = (await c.GetJsonAsync("/api/accounts")).EnumerateArray().Single(x => x.GetProperty("name").GetString() == "RUB").Id();
        await c.PostJsonAsync("/api/entries", new { accountId = rubles, kind = "expense", occurredOn = DateOnly.FromDateTime(DateTime.UtcNow), amountMinor = 117_201 });
        var month = (await c.GetJsonAsync("/api/reports/cashflow?months=1"))[0];
        Assert.Equal(1000, month.GetProperty("expenseMinor").GetInt64());
        Assert.Equal("RUB", Assert.Single(month.GetProperty("oldRates").EnumerateArray()).GetString());

        // Only the worker writes rates.
        foreach (var role in new[] { "ctrack_app", "ctrack_admin" })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(api.Db.ConnectionString(role), null, "update app.exchange_rates set per_euro = 1"))).SqlState);
    }
}
