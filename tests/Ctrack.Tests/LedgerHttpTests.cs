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
}
