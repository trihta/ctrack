using System.Net;
using System.Net.Http.Json;
namespace Ctrack.Tests;

/// <summary>
/// Financial ledger workflows over HTTP against an isolated PostgreSQL database.
/// These tests assert persisted balances and both sides of transfers, not just HTTP success.
/// </summary>
public class LedgerHttpTests
{
    private static async Task<ApiFactory> StartAsync() => new(await TestDatabase.CreateAsync());

    [Fact]
    public async Task Opening_balance_income_expense_and_transfer_keep_both_account_balances_consistent()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var owner = await api.UserAsync("ledger-owner");
        var client = api.As(owner);

        var everyday = (await client.PostJsonAsync("/api/accounts", new
        {
            name = "Everyday",
            openingMinor = 10_000,
            currency = "EUR",
        })).Id();
        var savings = (await client.PostJsonAsync("/api/accounts", new
        {
            name = "Savings",
            openingMinor = 2_000,
            currency = "EUR",
        })).Id();

        async Task<long> BalanceAsync(Guid accountId)
        {
            var accounts = (await client.GetJsonAsync("/api/accounts")).EnumerateArray();
            return accounts.Single(a => a.GetProperty("id").GetGuid() == accountId)
                .GetProperty("balanceMinor").GetInt64();
        }

        Assert.Equal(10_000L, await BalanceAsync(everyday));
        Assert.Equal(2_000L, await BalanceAsync(savings));

        await client.PostJsonAsync("/api/entries", new
        {
            accountId = everyday,
            kind = "income",
            occurredOn = "2026-12-01",
            amountMinor = 2_500,
            payee = "Salary",
        });
        Assert.Equal(12_500L, await BalanceAsync(everyday));
        Assert.Equal(2_000L, await BalanceAsync(savings));

        await client.PostJsonAsync("/api/entries", new
        {
            accountId = everyday,
            kind = "expense",
            occurredOn = "2026-12-02",
            amountMinor = 1_250,
            payee = "Groceries",
        });
        Assert.Equal(11_250L, await BalanceAsync(everyday));

        var transfer = (await client.PostJsonAsync("/api/entries", new
        {
            accountId = everyday,
            toAccountId = savings,
            kind = "transfer",
            occurredOn = "2026-12-03",
            amountMinor = 3_000,
            payee = "Move to savings",
        })).Id();

        // A transfer is one ledger row, visible from both accounts, and has opposite balance effects.
        Assert.Equal(8_250L, await BalanceAsync(everyday));
        Assert.Equal(5_000L, await BalanceAsync(savings));

        var outgoing = (await client.GetJsonAsync($"/api/accounts/{everyday}/entries?month=2026-12"))
            .EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == transfer);
        Assert.Equal("transfer", outgoing.GetProperty("kind").GetString());
        Assert.Equal(savings, outgoing.GetProperty("toAccountId").GetGuid());
        Assert.Equal(3_000L, outgoing.GetProperty("amountMinor").GetInt64());

        var incoming = (await client.GetJsonAsync($"/api/accounts/{savings}/entries?month=2026-12"))
            .EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == transfer);
        Assert.Equal(everyday, incoming.GetProperty("accountId").GetGuid());
        Assert.Equal("transfer", incoming.GetProperty("kind").GetString());

        // Transfers move money; they must not change the combined total.
        Assert.Equal(13_250L, (await BalanceAsync(everyday)) + (await BalanceAsync(savings)));
    }

    [Fact]
    public async Task Ledger_rejects_invalid_amounts_and_viewers_cannot_create_entries()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (owner, viewer) = (await api.UserAsync("ledger-owner"), await api.UserAsync("ledger-viewer"));
        var client = api.As(owner);
        var account = (await client.PostJsonAsync("/api/accounts", new { name = "Shared" })).Id();

        var invite = await client.PostAsJsonAsync($"/api/accounts/{account}/members",
            new { email = "ledger-viewer@example.com", role = "viewer" });
        Assert.Equal(HttpStatusCode.NoContent, invite.StatusCode);

        var viewerWrite = await api.As(viewer).PostAsJsonAsync("/api/entries", new
        {
            accountId = account,
            kind = "expense",
            occurredOn = "2026-12-10",
            amountMinor = 100,
        });
        Assert.Equal(HttpStatusCode.Forbidden, viewerWrite.StatusCode);

        var zero = await client.PostAsJsonAsync("/api/entries", new
        {
            accountId = account,
            kind = "expense",
            occurredOn = "2026-12-10",
            amountMinor = 0,
        });
        Assert.Equal(HttpStatusCode.BadRequest, zero.StatusCode);

        var negative = await client.PostAsJsonAsync("/api/entries", new
        {
            accountId = account,
            kind = "expense",
            occurredOn = "2026-12-10",
            amountMinor = -1,
        });
        Assert.Equal(HttpStatusCode.BadRequest, negative.StatusCode);

        var transferWithoutDestination = await client.PostAsJsonAsync("/api/entries", new
        {
            accountId = account,
            kind = "transfer",
            occurredOn = "2026-12-10",
            amountMinor = 100,
        });
        Assert.Equal(HttpStatusCode.BadRequest, transferWithoutDestination.StatusCode);

        var transferToSelf = await client.PostAsJsonAsync("/api/entries", new
        {
            accountId = account,
            toAccountId = account,
            kind = "transfer",
            occurredOn = "2026-12-10",
            amountMinor = 100,
        });
        Assert.Equal(HttpStatusCode.BadRequest, transferToSelf.StatusCode);

        Assert.Empty((await client.GetJsonAsync($"/api/accounts/{account}/entries?month=2026-12")).EnumerateArray());
        Assert.Equal(0L, (await client.GetJsonAsync("/api/accounts")).EnumerateArray().Single()
            .GetProperty("balanceMinor").GetInt64());
    }

    [Fact]
    public async Task Cashflow_report_reconciles_income_and_expenses_and_excludes_transfers()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var owner = await api.UserAsync("cashflow-owner");
        var client = api.As(owner);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var currentMonth = today.ToString("yyyy-MM");
        var account = (await client.PostJsonAsync("/api/accounts", new
        {
            name = "Cashflow",
            openingMinor = 50_000,
        })).Id();
        var savings = (await client.PostJsonAsync("/api/accounts", new
        {
            name = "Cashflow savings",
        })).Id();

        await client.PostJsonAsync("/api/entries", new
        {
            accountId = account, kind = "income", occurredOn = today.ToString("yyyy-MM-dd"),
            amountMinor = 120_000, payee = "Salary",
        });
        await client.PostJsonAsync("/api/entries", new
        {
            accountId = account, kind = "expense", occurredOn = today.ToString("yyyy-MM-dd"),
            amountMinor = 23_450, payee = "Groceries",
        });
        await client.PostJsonAsync("/api/entries", new
        {
            accountId = account, toAccountId = savings, kind = "transfer",
            occurredOn = today.ToString("yyyy-MM-dd"), amountMinor = 30_000,
        });

        var report = (await client.GetJsonAsync("/api/reports/cashflow?months=1")).EnumerateArray().Single();
        Assert.Equal(currentMonth, report.GetProperty("month").GetString());
        Assert.Equal(120_000L, report.GetProperty("incomeMinor").GetInt64());
        Assert.Equal(23_450L, report.GetProperty("expenseMinor").GetInt64());

        // Transfers affect balances but are not income or spending.
        var accounts = (await client.GetJsonAsync("/api/accounts")).EnumerateArray().ToList();
        // 500.00 to begin with, plus 1200.00, less 234.50 and the 300.00 that went to savings.
        Assert.Equal(116_550L, accounts.Single(a => a.GetProperty("id").GetGuid() == account)
            .GetProperty("balanceMinor").GetInt64());
        Assert.Equal(30_000L, accounts.Single(a => a.GetProperty("id").GetGuid() == savings)
            .GetProperty("balanceMinor").GetInt64());
    }

    [Fact]
    public async Task Category_budget_metadata_is_persisted_and_recent_entries_limit_is_bounded()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var owner = await api.UserAsync("category-owner");
        var client = api.As(owner);

        var category = (await client.PostJsonAsync("/api/categories", new
        {
            name = "Household",
            kind = "expense",
            group = "Living",
            monthlyBudgetMinor = 45_000,
            color = "#336699",
        })).Id();

        var stored = (await client.GetJsonAsync("/api/categories")).EnumerateArray()
            .Single(c => c.GetProperty("id").GetGuid() == category);
        Assert.Equal("Household", stored.GetProperty("name").GetString());
        Assert.Equal("expense", stored.GetProperty("kind").GetString());
        Assert.Equal("Living", stored.GetProperty("group").GetString());
        Assert.Equal(45_000L, stored.GetProperty("monthlyBudgetMinor").GetInt64());
        Assert.Equal("#336699", stored.GetProperty("color").GetString());

        var account = (await client.PostJsonAsync("/api/accounts", new { name = "Recent entries" })).Id();
        var today = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");
        for (var i = 1; i <= 3; i++)
        {
            await client.PostJsonAsync("/api/entries", new
            {
                accountId = account,
                kind = "expense",
                occurredOn = today,
                amountMinor = i * 100,
                payee = $"Purchase {i}",
                categoryId = category,
            });
        }

        var recent = (await client.GetJsonAsync("/api/entries/recent?limit=2")).EnumerateArray().ToList();
        Assert.Equal(2, recent.Count);
        Assert.Equal(new long[] { 300, 200 }, recent.Select(e => e.GetProperty("amountMinor").GetInt64()).ToArray());
        Assert.All(recent, e => Assert.Equal("Household", e.GetProperty("category").GetString()));

        // The API clamps oversized limits rather than returning an unbounded result.
        var clamped = (await client.GetJsonAsync("/api/entries/recent?limit=100000"));
        Assert.Equal(3, clamped.GetArrayLength());
    }


    [Fact]
    public async Task Account_ledger_month_filter_keeps_entries_in_the_selected_calendar_month()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var owner = await api.UserAsync("month-filter-owner");
        var client = api.As(owner);
        var account = (await client.PostJsonAsync("/api/accounts", new { name = "Monthly ledger" })).Id();

        foreach (var (date, amount) in new[]
        {
            ("2026-11-30", 100L),
            ("2026-12-01", 200L),
            ("2026-12-31", 300L),
            ("2027-01-01", 400L),
        })
        {
            await client.PostJsonAsync("/api/entries", new
            {
                accountId = account,
                kind = "expense",
                occurredOn = date,
                amountMinor = amount,
                payee = $"Purchase {amount}",
            });
        }

        var december = (await client.GetJsonAsync($"/api/accounts/{account}/entries?month=2026-12"))
            .EnumerateArray().ToList();
        Assert.Equal(2, december.Count);
        Assert.Equal(new long[] { 300, 200 }, december.Select(e => e.GetProperty("amountMinor").GetInt64()).ToArray());
        Assert.All(december, e => Assert.StartsWith("2026-12-", e.GetProperty("occurredOn").GetString()));

        var november = (await client.GetJsonAsync($"/api/accounts/{account}/entries?month=2026-11"))
            .EnumerateArray().ToList();
        Assert.Single(november);
        Assert.Equal(100L, november[0].GetProperty("amountMinor").GetInt64());
    }

}
