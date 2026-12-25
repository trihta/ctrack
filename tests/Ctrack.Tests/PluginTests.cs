using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ctrack.DockerGate;
using Ctrack.Plugins;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>The foundation all plugins stand on (docs/plugins.md). The console's page is in AdminHttpTests, the stack file in deploy/plugins.test.sh.</summary>
public sealed class PluginTests
{
    private const string Good = """
        {"contract":1,"id":"abc","name":{"en":"A","sl":"A"},"about":{"en":"B","sl":"B"},"runsOn":["server"],"may":["add:dates"],"hosts":["api.example.com"],"pages":[{"id":"main","title":{"en":"M","sl":"M"},"place":"finance","kinds":["thing"]}]}
        """;

    [Fact]
    public void Only_a_right_description_counts()
    {
        Assert.Equal("plugin-abc", Plugin.Parse(Good).Service);
        Assert.Contains(Plugin.All, p => p.Id == "example" && p.ToTry && p.Storage is null);
        Assert.All(Plugin.All, p => Assert.Null(p.Problem()));
        Assert.Equal(Plugin.All.Count, Plugin.All.Select(p => p.Id).Distinct().Count());
        foreach (var (from, to) in new[]
        {
            ("\"contract\":1", "\"contract\":2"), ("abc", "../api"), ("abc", "a-b"), ("abc", "A"), ("add:dates", "read:everything"), ("\"add:dates\"", "\"add:dates\",\"add:dates\""),
            ("api.example.com", "https://api.example.com"), ("api.example.com", "*"), ("[\"server\"]", "[\"moon\"]"), ("[\"server\"]", "[]"), (",\"sl\":\"A\"", ""), ("\"hosts\"", "\"host\""),
            ("\"hosts\"", "\"storage\":{},\"hosts\""), ("{\"en\":\"B\"", "{\"en\":\" \""), ("finance", "sidebar"), ("\"thing\"", "\"date\""), ("\"thing\"", "\"No good\""), ("\"main\"", "\"a/b\""), ("\"hosts\"", "\"image\":\"evil/image\",\"hosts\""),
        })
            Assert.Throws<InvalidDataException>(() => Plugin.Parse(Good.Replace(from, to)));
        Assert.Throws<InvalidDataException>(() => Plugin.Parse("null"));
        Assert.NotNull((Plugin.Parse(Good) with { May = ["add:entries"], Pages = [] }).Problem()); // nowhere to bind its accounts
    }

    [Fact]
    public async Task Each_person_switches_a_plugin_on_and_agrees_to_what_it_may_do()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var (ana, bor) = (await api.UserAsync("ana"), await api.UserAsync("bor"));
        var (a, b) = (api.As(ana), api.As(bor));
        var (admin, app, super) = (api.Db.ConnectionString("ctrack_admin"), api.Db.ConnectionString("ctrack_app"), api.Db.ConnectionString("super"));
        async Task<HttpStatusCode> OnAsync(HttpClient c, string id, params string[] allow) => (await c.PutAsJsonAsync($"/api/plugins/{id}", new { allow })).StatusCode;
        async Task<JsonElement> ExampleAsync(HttpClient c) => (await c.GetJsonAsync("/api/plugins")).EnumerateArray().Single();

        // Not installed: nobody sees it, and it can't be switched on past the page either.
        Assert.Equal(0, (await a.GetJsonAsync("/api/plugins")).GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, await OnAsync(a, "example", "add:dates"));
        await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(app, ana, "insert into app.plugin_people (plugin) values ('example')"));

        await Q.Exec(admin, null, "insert into app.plugins (id) values ('example'), ('unknown')"); // one that this release doesn't have is left out
        var example = await ExampleAsync(a);
        Assert.Equal((false, "Primer"), (example.GetProperty("on").GetBoolean(), example.GetProperty("name").GetProperty("sl").GetString()));
        foreach (var wrong in new string[][] { [], ["add:dates", "add:entries"], ["add:entries"] }) Assert.Equal(HttpStatusCode.Conflict, await OnAsync(a, "example", wrong));
        Assert.Equal(HttpStatusCode.NoContent, await OnAsync(a, "example", "add:dates"));
        Assert.True((await ExampleAsync(a)).GetProperty("on").GetBoolean());
        Assert.False((await ExampleAsync(b)).GetProperty("on").GetBoolean());

        // An update that wants more asks again; until then the old agreement counts.
        await Q.Exec(super, null, "update app.plugin_people set allowed = '{}'");
        Assert.Equal("add:dates", (await ExampleAsync(a)).GetProperty("asks")[0].GetString());

        // The console learns how many, never who.
        Assert.Equal(1L, await Q.Scalar<long>(admin, null, "select r_people from app.plugin_use() where r_plugin = 'example'"));
        Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(admin, null, "select * from app.plugin_people"))).SqlState);
        Assert.Equal(0L, await Q.Scalar<long>(app, bor, "select count(*) from app.plugin_people"));
        foreach (var sql in new[] { "insert into app.plugins (id) values ('mine')", "update app.plugins set state = 'on'", "delete from app.plugins" })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(app, ana, sql))).SqlState);

        // Switched off for all, it is gone from the page and comes back as it was; deleted, nothing is left.
        await Q.Exec(admin, null, "update app.plugins set state = 'off' where id = 'example'");
        Assert.Equal(0, (await a.GetJsonAsync("/api/plugins")).GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, await OnAsync(b, "example", "add:dates"));
        await Q.Exec(admin, null, "update app.plugins set state = 'on' where id = 'example'");
        Assert.True((await ExampleAsync(a)).GetProperty("on").GetBoolean());
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync("/api/plugins/example")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.DeleteAsync("/api/plugins/example")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, await OnAsync(b, "example", "add:dates"));
        await Q.Exec(admin, null, "delete from app.plugins where id = 'example'");
        Assert.Equal(0L, await Q.Scalar<long>(super, null, "select count(*) from app.plugin_people"));
    }

    [Fact]
    public async Task The_gate_starts_and_stops_plugins_and_nothing_else()
    {
        FakeDocker.Container plugin = new(FakeDocker.Id('a'), "plugin-example", Status: "created"), core = new(FakeDocker.Id('b'), "postgres"), foreign = new(FakeDocker.Id('c'), "plugin-other", Project: "someone-else");
        await using var docker = await FakeDocker.StartAsync(plugin, core, foreign);
        using var gate = new DockerApi(docker.Socket, "ctrack", NullLogger<DockerApi>.Instance);
        foreach (var id in new[] { "", "../postgres", "Example", "example/../../x", "-x", plugin.Id }) Assert.Equal(RestartResult.NotAllowed, await gate.SwitchPluginAsync(id, false));
        foreach (var id in new[] { "postgres", "other", "nothere" }) Assert.Equal(RestartResult.NotFound, await gate.SwitchPluginAsync(id, false));
        Assert.False(docker.Asked("POST"));
        Assert.Equal(RestartResult.Done, await gate.SwitchPluginAsync("example", true));
        Assert.Equal(RestartResult.Done, await gate.SwitchPluginAsync("example", true)); // it runs already
        Assert.True(docker.Asked($"POST /containers/{plugin.Id}/start"));
        Assert.Equal(RestartResult.Done, await gate.SwitchPluginAsync("example", false));
        Assert.True(docker.Asked($"POST /containers/{plugin.Id}/stop?t=30"));
        Assert.Equal("exited", (await gate.ServicesAsync(default)).Single(s => s.Service == "plugin-example").State);
    }
}
