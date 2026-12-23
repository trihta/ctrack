using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ctrack.Api;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>Long lists come a page at a time, and programs that were revoked can be deleted by their owner.</summary>
public class ListAndAgentTests
{
    private static async Task<(ApiFactory Api, HttpClient Ana, HttpClient Bor, Guid AnaId, string Super)> SetUpAsync()
    {
        var api = new ApiFactory(await TestDatabase.CreateAsync());
        var (ana, bor) = (await api.UserAsync("ana"), await api.UserAsync("bor"));
        return (api, api.As(ana), api.As(bor), ana, api.Db.ConnectionString("super"));
    }

    private static async Task<(List<JsonElement> Rows, int Total)> PageAsync(HttpClient c, string url)
    {
        var answer = await c.GetAsync(url);
        return ([.. (await answer.JsonAsync()).EnumerateArray()], int.Parse(answer.Headers.GetValues(Sql.TotalHeader).Single()));
    }

    [Fact]
    public async Task Every_scan_can_be_reached_a_page_at_a_time()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var (api, a, b, ana, super) = await SetUpAsync();
        await using var _ = api;
        // Several of the same moment: none may show twice or never.
        await Q.Exec(super, null, $"""
            insert into app.receipt_scans (created_by, content_type, image, status, result, created_at)
            select '{ana}', 'image/png', '\x00', 'read', jsonb_build_object('store', 'Shop ' || i), now() - (i / 10) * interval '1 day' from generate_series(1, 120) i
            """);
        var seen = new List<Guid>();
        foreach (var offset in new[] { 0, 50, 100 })
        {
            var (rows, total) = await PageAsync(a, $"/api/receipts/scans?offset={offset}&limit=50");
            Assert.Equal((120, Math.Min(50, 120 - offset)), (total, rows.Count));
            seen.AddRange(rows.Select(r => r.Id()));
        }
        Assert.Equal(120, seen.Distinct().Count());
        // As the app asked before; past the end; and numbers that make no sense.
        Assert.Equal(50, (await PageAsync(a, "/api/receipts/scans")).Rows.Count);
        var (none, all) = await PageAsync(a, "/api/receipts/scans?offset=500");
        Assert.Equal((0, 120), (none.Count, all));
        Assert.Equal(100, (await PageAsync(a, "/api/receipts/scans?offset=-5&limit=100000")).Rows.Count);
        Assert.Single((await PageAsync(a, "/api/receipts/scans?limit=0")).Rows);
        // Nobody else's are counted.
        Assert.Equal((0, 0), ((await PageAsync(b, "/api/receipts/scans")).Rows.Count, (await PageAsync(b, "/api/receipts/scans")).Total));
    }

    [Fact]
    public async Task The_costs_of_an_asset_have_pages_and_count_only_what_one_sees()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var (api, a, b, ana, super) = await SetUpAsync();
        await using var _ = api;
        var bor = await api.UserAsync("bor");
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await Q.Exec(super, null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{bor}', 'member')");
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Joint", communityId = home })).Id();
        var flat = (await a.PostJsonAsync("/api/items", new { name = "Flat", communityId = home })).Id();
        await Q.Exec(super, ana, $"""
            with e as (insert into app.entries (account_id, created_by, kind, occurred_on, amount_minor, currency, visibility)
                       select '{account}', '{ana}', 'expense', date '2026-01-01' + i / 5, 100 + i, 'EUR', case when i <= 10 then 'amount_only' else 'account' end from generate_series(1, 60) i returning id),
                 d as (insert into app.entry_details (entry_id, payee_text) select id, 'SECRET' from e)
            insert into app.entry_item_links (entry_id, item_id) select id, '{flat}' from e
            """);
        var url = $"/api/items/{flat}/costs";
        var (first, total) = await PageAsync(a, url + "?limit=25");
        var rest = (await PageAsync(a, url + "?offset=25&limit=100")).Rows;
        Assert.Equal((60, 25, 35), (total, first.Count, rest.Count));
        Assert.Equal(60, first.Concat(rest).Select(r => r.GetProperty("entryId").GetGuid()).Distinct().Count());
        // The ten private ones are neither listed nor counted for the other member, and a stranger sees nothing.
        Assert.Equal((50, 50), ((await PageAsync(b, url + "?limit=100")).Rows.Count, (await PageAsync(b, url)).Total));
        Assert.Equal(0, (await PageAsync(api.As(await api.UserAsync("eva")), url)).Total);
    }

    [Fact]
    public async Task A_revoked_receipt_agent_is_deleted_by_its_owner_and_receipts_stay()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var (api, a, b, ana, super) = await SetUpAsync();
        await using var _ = api;
        var code = (await a.PostJsonAsync("/api/agents/pairing", new { name = "PC" })).GetProperty("code").GetString();
        var agent = (await api.As(null).PostJsonAsync("/agent/pair", new { code })).GetProperty("agentId").GetGuid();
        await Q.Exec(super, null, $"insert into app.receipt_scans (created_by, content_type, image, status, reader, agent_id, read_at) values ('{ana}', 'image/png', '\\x00', 'read', 'agent', '{agent}', now())");

        // One that works has to be revoked first, also in the database.
        Assert.Equal(HttpStatusCode.NotFound, (await a.DeleteAsync($"/api/agents/{agent}")).StatusCode);
        await Q.Exec(api.Db.ConnectionString("ctrack_app"), ana, $"delete from app.ocr_agents where id = '{agent}'");
        Assert.Single((await a.GetJsonAsync("/api/agents")).EnumerateArray());
        await a.PostJsonAsync($"/api/agents/{agent}/revoke", new { });
        Assert.Equal(HttpStatusCode.NotFound, (await b.DeleteAsync($"/api/agents/{agent}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/agents/{agent}")).StatusCode);

        Assert.Empty((await a.GetJsonAsync("/api/agents")).EnumerateArray());
        var scan = Assert.Single((await a.GetJsonAsync("/api/receipts/scans")).EnumerateArray());
        Assert.Equal("read", scan.GetProperty("status").GetString());
        Assert.Equal(1L, await Q.Scalar<long>(super, null, $"select count(*) from app.audit_log where action = 'agent.delete' and target = '{agent}'"));
    }

    [Fact]
    public async Task A_revoked_backup_computer_is_deleted_by_its_owner_with_its_history()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var (api, a, b, ana, super) = await SetUpAsync();
        await using var _ = api;
        var app = api.Db.ConnectionString("ctrack_app");
        var code = (await a.PostJsonAsync("/api/backups/pairing", new { name = "PC" })).GetProperty("code").GetString();
        var paired = await api.As(null).PostJsonAsync("/agent/backup/pair", new { code });
        var (id, token) = (paired.GetProperty("agentId").GetGuid(), paired.GetProperty("token").GetString());
        await Q.Exec(super, null, $"insert into app.backup_runs (agent_id, bytes, copies) values ('{id}', 5, 1)");
        var system = await Q.Scalar<Guid>(super, null, "insert into app.backup_agents (owner_id, name, token_hash, revoked_at) values (null, 'Server', '\\x05', now()) returning id");

        Assert.Equal(HttpStatusCode.NotFound, (await a.DeleteAsync($"/api/backups/{id}")).StatusCode);
        await Q.Exec(app, ana, $"delete from app.backup_agents where id = '{id}'");
        await a.PostAsJsonAsync($"/api/backups/{id}/revoke", new { });
        // Revoked it still shows, so that it can be deleted; it isn't late and can't be changed any more.
        var shown = Assert.Single((await a.GetJsonAsync("/api/backups")).EnumerateArray());
        Assert.Equal((JsonValueKind.String, false), (shown.GetProperty("revokedAt").ValueKind, shown.GetProperty("late").GetBoolean()));
        Assert.Equal(HttpStatusCode.NotFound, (await b.DeleteAsync($"/api/backups/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.DeleteAsync($"/api/backups/{system}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/backups/{id}")).StatusCode);

        Assert.Empty((await a.GetJsonAsync("/api/backups")).EnumerateArray());
        Assert.Equal((0L, 1L), (await Q.Scalar<long>(super, null, "select count(*) from app.backup_runs"), await Q.Scalar<long>(super, null, "select count(*) from app.backup_agents")));
        var program = api.CreateClient();
        program.DefaultRequestHeaders.Authorization = new("Bearer", token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await program.PostAsJsonAsync("/agent/backup/heartbeat", new { })).StatusCode);
    }
}
