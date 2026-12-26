using System.Net;
using System.Net.Http.Json;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>Links that let somebody join a community, from the side of whoever has one and shouldn't get in.</summary>
public class CommunityLinkTests
{
    private sealed record Home(ApiFactory Api, HttpClient Ana, HttpClient Bor, HttpClient Eve, Guid AnaId, Guid BorId, Guid EveId, Guid Id) : IAsyncDisposable
    {
        public string App => Api.Db.ConnectionString("ctrack_app");
        public string Super => Api.Db.ConnectionString("super");
        public async Task<string> LinkAsync(HttpClient by, string role = "member", Guid? community = null) => (await by.PostJsonAsync($"/api/communities/{community ?? Id}/links", new { role })).GetProperty("token").GetString()!;
        public Task<HttpResponseMessage> JoinAsync(HttpClient who, string token) => who.PostAsJsonAsync("/api/community-links/join", new { token });
        public Task<HttpResponseMessage> LookAsync(HttpClient who, string token) => who.PostAsJsonAsync("/api/community-links/look", new { token });
        public Task<string?> RoleAsync(Guid who) => Q.Scalar<string?>(Super, null, $"select role from app.community_members where community_id = '{Id}' and user_id = '{who}'");
        public ValueTask DisposeAsync() => Api.DisposeAsync();
    }

    /// <summary>Ana owns it, Bor is an admin, Eve a stranger. Nobody's address is needed.</summary>
    private static async Task<Home> SetUpAsync()
    {
        var api = new ApiFactory(await TestDatabase.CreateAsync());
        var (ana, bor, eve) = (await api.UserAsync("ana"), await api.UserAsync("bor"), await api.UserAsync("eve"));
        await Q.Exec(api.Db.ConnectionString("super"), null, "update app.users set email_verified = false");
        var id = (await api.As(ana).PostJsonAsync("/api/communities", new { name = "Secret home" })).Id();
        var h = new Home(api, api.As(ana), api.As(bor), api.As(eve), ana, bor, eve, id);
        Assert.Equal(HttpStatusCode.OK, (await h.JoinAsync(h.Bor, await h.LinkAsync(h.Ana, "admin"))).StatusCode);
        Assert.Equal("admin", await h.RoleAsync(bor));
        return h;
    }

    [Fact]
    public async Task A_link_lets_one_person_in_with_its_role()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync();
        var token = await h.LinkAsync(h.Ana, "viewer");
        var seen = await (await h.LookAsync(h.Eve, token)).JsonAsync();
        Assert.Equal(("Secret home", "ana", "viewer", false), (seen.GetProperty("community").GetString(), seen.GetProperty("invitedBy").GetString(), seen.GetProperty("role").GetString(), seen.GetProperty("member").GetBoolean()));
        Assert.Null(await h.RoleAsync(h.EveId)); // looking joins nobody
        // Many at the same moment, two people with the same link: one gets in.
        var luka = await h.Api.UserAsync("luka");
        var all = await Task.WhenAll(new[] { h.Eve, h.Api.As(luka), h.Eve, h.Api.As(luka) }.Select(who => h.JoinAsync(who, token)));
        Assert.Contains(all, r => r.IsSuccessStatusCode);
        Assert.Equal(3L, await Q.Scalar<long>(h.Super, null, $"select count(*) from app.community_members where community_id = '{h.Id}'"));
        Assert.Equal("viewer", await h.RoleAsync(h.EveId) ?? await h.RoleAsync(luka));
        // Used up, also for whoever wasn't quick enough and for looking.
        foreach (var who in new[] { h.Api.As(await h.Api.UserAsync("vanessa")), h.Eve }) Assert.Equal(HttpStatusCode.BadRequest, (await h.LookAsync(who, token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.JoinAsync(h.Api.As(await h.Api.UserAsync("tina")), token)).StatusCode);
    }

    [Fact]
    public async Task Without_the_secret_or_an_account_there_is_nothing_to_see()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync();
        var token = await h.LinkAsync(h.Ana);
        foreach (var url in new[] { "look", "join" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await h.Api.As(null).PostAsJsonAsync($"/api/community-links/{url}", new { token })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await h.Api.As(h.EveId, csrf: false).PostAsJsonAsync($"/api/community-links/{url}", new { token })).StatusCode);
            Assert.False((await h.Eve.GetAsync($"/api/community-links/{url}?token={token}")).IsSuccessStatusCode); // never by following an address
            foreach (var bad in new[] { "", "x", new string('a', 43), token[..42] + (token[42] == 'A' ? 'E' : 'A'), "' or 1=1 --" })
            {
                var r = await h.Eve.PostAsJsonAsync($"/api/community-links/{url}", new { token = bad });
                Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
                Assert.DoesNotContain("Secret", await r.Content.ReadAsStringAsync());
            }
        }
        Assert.Null(await h.RoleAsync(h.EveId));
        Assert.Empty((await h.Eve.GetJsonAsync($"/api/communities/{h.Id}/links")).EnumerateArray());
        Assert.Equal(0L, await Q.Scalar<long>(h.App, h.EveId, "select count(id) from app.community_links"));
        Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(h.App, h.AnaId, "select token_hash from app.community_links"))).SqlState);
        foreach (var role in new[] { "ctrack_admin", "ctrack_worker" })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(h.Api.Db.ConnectionString(role), null, "select count(*) from app.community_links"))).SqlState);
        // What is stored and written down isn't the secret, nor who is meant.
        Assert.DoesNotContain(token, await Q.Scalar<string>(h.Super, null, "select string_agg(l::text, ' ') from app.community_links l"));
        Assert.Equal("{}", await Q.Scalar<string>(h.Super, null, "select string_agg(distinct meta::text, ',') from app.audit_log where action like 'community.link%'"));
    }

    [Fact]
    public async Task Only_who_may_invite_makes_links_and_never_above_the_roles_there_are()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync();
        await h.JoinAsync(h.Eve, await h.LinkAsync(h.Bor));
        Assert.Equal("member", await h.RoleAsync(h.EveId));
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Eve.PostAsJsonAsync($"/api/communities/{h.Id}/links", new { role = "admin" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Api.As(await h.Api.UserAsync("luka")).PostAsJsonAsync($"/api/communities/{h.Id}/links", new { role = "viewer" })).StatusCode);
        foreach (var role in new[] { "owner", "", "root" }) Assert.Equal(HttpStatusCode.BadRequest, (await h.Ana.PostAsJsonAsync($"/api/communities/{h.Id}/links", new { role })).StatusCode);
        // Past the functions, and with a link of another community of one's own.
        foreach (var sql in new[] { $"insert into app.community_links (token_hash, community_id, role, made_by) values (sha256('x'), '{h.Id}', 'admin', '{h.EveId}')", "update app.community_links set role = 'admin'", "delete from app.community_links" })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(h.App, h.EveId, sql))).SqlState);
        var own = (await h.Eve.PostJsonAsync("/api/communities", new { name = "Eve's" })).Id();
        await h.JoinAsync(h.Eve, await h.LinkAsync(h.Eve, "admin", own));
        Assert.Equal("member", await h.RoleAsync(h.EveId));
        // Nobody becomes more, or less, by a link for something they are in already; and it isn't used up.
        var admin = await h.LinkAsync(h.Ana, "admin");
        Assert.Equal(HttpStatusCode.OK, (await h.JoinAsync(h.Eve, admin)).StatusCode);
        Assert.Equal("member", await h.RoleAsync(h.EveId));
        Assert.Equal(HttpStatusCode.OK, (await h.LookAsync(h.Api.As(await h.Api.UserAsync("vanessa")), admin)).StatusCode);
        // Ten open ones at most, also when all are asked for at once.
        await Task.WhenAll(Enumerable.Range(0, 15).Select(_ => h.Ana.PostAsJsonAsync($"/api/communities/{h.Id}/links", new { role = "viewer" })));
        Assert.Equal(10, (await h.Ana.GetJsonAsync($"/api/communities/{h.Id}/links")).GetArrayLength());
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("lowered")]
    [InlineData("left and came back")]
    [InlineData("disabled")]
    [InlineData("withdrawn")]
    [InlineData("expired")]
    [InlineData("opened long ago")]
    [InlineData("deleted")]
    public async Task A_link_ends_with(string what)
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync();
        var token = await h.LinkAsync(h.Bor, "admin"); // Bor's
        Assert.Equal(HttpStatusCode.OK, (await h.LookAsync(h.Eve, token)).StatusCode);
        var members = $"/api/communities/{h.Id}/members/{h.BorId}";
        switch (what)
        {
            case "removed": Assert.True((await h.Ana.DeleteAsync(members)).IsSuccessStatusCode); break;
            case "lowered": Assert.True((await h.Ana.PutAsJsonAsync(members, new { role = "member" })).IsSuccessStatusCode); break;
            case "left and came back":
                Assert.True((await h.Bor.DeleteAsync(members)).IsSuccessStatusCode);
                await h.JoinAsync(h.Bor, await h.LinkAsync(h.Ana, "admin"));
                Assert.Equal("admin", await h.RoleAsync(h.BorId));
                break;
            case "disabled": await Q.Exec(h.Super, null, $"update app.users set status = 'disabled' where id = '{h.BorId}'"); break;
            case "withdrawn":
                var id = (await h.Ana.GetJsonAsync($"/api/communities/{h.Id}/links"))[0].Id();
                Assert.Equal(HttpStatusCode.NotFound, (await h.Eve.DeleteAsync($"/api/community-links/{id}")).StatusCode);
                Assert.Equal(HttpStatusCode.NoContent, (await h.Ana.DeleteAsync($"/api/community-links/{id}")).StatusCode);
                break;
            case "expired": await Q.Exec(h.Super, null, "update app.community_links set expires_at = now()"); break;
            case "opened long ago": await Q.Exec(h.Super, null, "update app.community_links set opened_at = now() - interval '61 minutes'"); break;
            case "deleted": Assert.True((await h.Ana.DeleteAsync($"/api/communities/{h.Id}?withEverything=true")).IsSuccessStatusCode); break;
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await h.LookAsync(h.Eve, token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.JoinAsync(h.Eve, token)).StatusCode);
        Assert.Null(await h.RoleAsync(h.EveId));
    }
}
