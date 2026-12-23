using System.Text;
using System.Text.Json;
using Ctrack.DockerGate;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ctrack.Tests;

/// <summary>The gate to Docker: what it lets through of containers, logs and restarts, against a made-up Docker on a real socket.</summary>
public class DockerGateTests
{
    private static readonly FakeDocker.Container Api = new(FakeDocker.Id('a'), "api");
    private static readonly FakeDocker.Container Caddy = new(FakeDocker.Id('b'), "caddy");
    private static readonly FakeDocker.Container Foreign = new(FakeDocker.Id('c'), "api", Project: "someone-else");
    private static readonly FakeDocker.Container OneOff = new(FakeDocker.Id('d'), "admin", OneOff: "True");

    private static DockerApi Gate(FakeDocker docker) => new(docker.Socket, "ctrack", NullLogger<DockerApi>.Instance);
    private static LogQuery Query(string? service = null, string? level = null, string? text = null, int limit = 200, DateTimeOffset? since = null, DateTimeOffset? until = null) =>
        new(service, since, until, level, text, limit);

    [Fact]
    public async Task Only_this_project_is_listed_and_never_its_settings()
    {
        await using var docker = await FakeDocker.StartAsync(Api, Caddy, Foreign, OneOff);
        using var gate = Gate(docker);
        var services = await gate.ServicesAsync(default);
        Assert.Equal(["api", "caddy"], services.Select(s => s.Service));
        var api = services[0];
        Assert.Equal(("running", "healthy", 2, "ctrack-api:1a2b3c", true), (api.State, api.Health, api.Restarts, api.Image, api.CanRestart));
        Assert.Equal(new DateTime(2026, 12, 23, 8, 0, 0), api.Since!.Value.UtcDateTime, TimeSpan.FromSeconds(1));
        Assert.False(services[1].CanRestart);
        var everything = JsonSerializer.Serialize(services);
        foreach (var secret in new[] { FakeDocker.Password, "secret-folder", "Env", "Mounts" }) Assert.DoesNotContain(secret, everything);
        // Not even looked at.
        Assert.False(docker.Asked($"GET /containers/{Foreign.Id}"));
        Assert.False(docker.Asked($"GET /containers/{OneOff.Id}"));
        Assert.True(docker.Asked("GET /containers/json?all=true&filters=%7B%22label%22%3A%5B%22com.docker.compose.project%3Dctrack%22"));
    }

    [Fact]
    public async Task Restarts_only_what_is_on_the_list()
    {
        await using var docker = await FakeDocker.StartAsync(Api, Caddy, Foreign with { Service = "worker" });
        using var gate = Gate(docker);
        foreach (var service in new[] { "caddy", "docker-gate", "migrator", "", "API", Api.Id, "../containers/json", $"{Api.Id}/kill?x=" })
            Assert.Equal(RestartResult.NotAllowed, await gate.RestartAsync(service));
        Assert.Equal(RestartResult.NotFound, await gate.RestartAsync("worker"));    // there is one, but it belongs to another project
        Assert.False(docker.Asked("POST"));
        Assert.Equal(RestartResult.Done, await gate.RestartAsync("api"));
        Assert.True(docker.Asked($"POST /containers/{Api.Id}/restart?t=30"));
    }

    [Fact]
    public async Task The_console_gets_its_answer_before_it_is_restarted()
    {
        var admin = new FakeDocker.Container(FakeDocker.Id('e'), "admin");
        await using var docker = await FakeDocker.StartAsync(admin);
        using var gate = Gate(docker);
        Assert.Equal(RestartResult.Started, await gate.RestartAsync("admin"));
        Assert.False(docker.Asked("POST"));
        for (var i = 0; i < 100 && !docker.Asked("POST"); i++) await Task.Delay(100);
        Assert.True(docker.Asked($"POST /containers/{admin.Id}/restart"));
    }

    [Fact]
    public async Task Logs_of_unknown_or_foreign_containers_are_refused()
    {
        await using var docker = await FakeDocker.StartAsync(Api, Foreign with { Service = "worker" });
        docker.Logs[Foreign.Id] = FakeDocker.Lines("info: not yours");
        using var gate = Gate(docker);
        foreach (var service in new[] { "worker", Foreign.Id, "..", "api/../../x" }) Assert.Null(await gate.LogsAsync(Query(service), default));
        Assert.Empty((await gate.LogsAsync(Query(), default))!.Entries);
        Assert.False(docker.Asked($"GET /containers/{Foreign.Id}"));
    }

    [Fact]
    public async Task Logs_are_filtered_newest_first_and_limited()
    {
        await using var docker = await FakeDocker.StartAsync(Api, Caddy);
        docker.Logs[Api.Id] = FakeDocker.Lines("info: One[0]", "      first", "warn: Two[0]", "      second", "fail: Three[0]", "      \u001b[31mthird\u001b[0m <b>");
        docker.Logs[Caddy.Id] = FakeDocker.Lines("""{"level":"error","logger":"http.log.error","msg":"dial tcp: lookup api","request":{"remote_ip":"203.0.113.9","method":"GET","uri":"/api/entries?search=lekarna","headers":{"Cookie":["REDACTED"]}},"status":502}""");
        using var gate = Gate(docker);
        async Task<LogPage> Get(LogQuery q) => (await gate.LogsAsync(q, default))!;

        var all = await Get(Query());
        Assert.False(all.Cut);
        Assert.Equal(4, all.Entries.Count);
        Assert.Equal(all.Entries.OrderByDescending(e => e.At), all.Entries);
        var api = (await Get(Query("api"))).Entries;
        Assert.Equal(["error", "warning", "info"], api.Select(e => e.Level));
        Assert.Equal("Three[0]\n      third <b>", api[0].Text);
        Assert.Equal(2, (await Get(Query("api", "warning"))).Entries.Count);
        Assert.Equal("One[0]\n      first", Assert.Single((await Get(Query("api", text: "FIRST"))).Entries).Text);
        var two = await Get(Query("api", limit: 2));
        Assert.True(two.Cut);
        Assert.Equal(["error", "warning"], two.Entries.Select(e => e.Level));

        var caddy = Assert.Single((await Get(Query("caddy"))).Entries);
        Assert.Contains("http.log.error: dial tcp: lookup api", caddy.Text);
        Assert.Contains("GET /api/entries?(hidden)", caddy.Text);
        Assert.DoesNotContain("lekarna", caddy.Text);
        Assert.DoesNotContain("203.0.113.9", caddy.Text);
        // What is hidden can't be found by searching either.
        Assert.Empty((await Get(Query(text: "lekarna"))).Entries);

        // A period in the past is read whole: Docker counts "the last lines" from now.
        Assert.Empty((await Get(Query("api", since: DateTimeOffset.UtcNow.AddDays(-2), until: DateTimeOffset.UtcNow.AddDays(-1)))).Entries);
        Assert.True(docker.Asked($"GET /containers/{Api.Id}/logs?stdout=true&stderr=true&timestamps=true&tail=all&since="));
    }

    [Fact]
    public async Task Frames_become_lines()
    {
        static async Task<(List<string> Lines, bool Complete)> Read(byte[] bytes, bool tty = false, long max = 1 << 20)
        {
            var lines = new List<string>();
            return (lines, await DockerLogStream.ReadAsync(new Dribble(bytes), tty, max, lines.Add, default));
        }
        const string time = "2026-12-23T10:00:00.123456789Z";
        // Two streams mixed, a line in two frames (the second repeats the time), several lines in one, and letters of several bytes.
        var (lines, complete) = await Read([.. FakeDocker.Frame($"{time} long "), .. FakeDocker.Frame($"{time} error\n", 2), .. FakeDocker.Frame($"{time} line š\n{time} next\n"), .. FakeDocker.Frame($"{time} end")]);
        Assert.True(complete);
        Assert.Equal([$"{time} error", $"{time} long line š", $"{time} next", $"{time} end"], lines);

        Assert.Equal([$"{time} plain", "text"], (await Read(Encoding.UTF8.GetBytes($"{time} plain\ntext\n"), tty: true)).Lines);
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(Encoding.UTF8.GetBytes("this is not Docker")));
        Assert.Equal([$"{time} cut"], (await Read(FakeDocker.Frame($"{time} cut off here")[..(8 + time.Length + 4)])).Lines);

        // One endless line, and too much altogether.
        Assert.InRange(Assert.Single((await Read(FakeDocker.Frame(time + " " + new string('x', 500_000) + "\n"))).Lines).Length, 1000, DockerLogStream.MaxLine + 40);
        Assert.False((await Read([.. Enumerable.Repeat(FakeDocker.Frame($"{time} x\n"), 1000).SelectMany(f => f)], max: 5000)).Complete);
    }

    [Fact]
    public void What_the_database_logs_shows_no_contents()
    {
        string[] log =
        [
            "PostgreSQL Database directory appears to contain a database; Skipping initialization",
            "",
            "2026-12-23 10:00:00.000 UTC [1] LOG:  database system is ready to accept connections",
            "2026-12-23 10:00:01.000 UTC [12] ERROR:  duplicate key value violates unique constraint \"payees_name_key\"",
            "2026-12-23 10:00:01.000 UTC [12] DETAIL:  Key (name)=(Lekarna Kranj) already exists.",
            "2026-12-23 10:00:01.000 UTC [12] STATEMENT:  insert into app.payees (name)",
            "\tvalues ('Lekarna Kranj')",
            "2026-12-23 10:00:02.000 UTC [12] ERROR:  new row for relation \"entries\" violates check constraint \"entries_amount_minor_check\"",
            "2026-12-23 10:00:02.000 UTC [12] DETAIL:  Failing row contains (1, Lekarna, 4250).",
            "2026-12-23 10:00:03.000 UTC [12] ERROR:  invalid input syntax for type uuid: \"Lekarna \"in\" Kranj\"",
            "2026-12-23 10:00:03.000 UTC [12] CONTEXT:  unnamed portal parameter $1 = 'Lekarna'",
            "2026-12-23 10:00:04.000 UTC [12] ERROR:  invalid input value for enum: \"Lekarna",
            "Kranj\"",
            "2026-12-23 10:00:05.000 UTC [12] LOG:  duration: 1200.500 ms  statement: select 'Lekarna'",
            "2026-12-23 10:00:06.000 UTC [12] LOG:  execute <unnamed>: select 'Lekarna'",
            "2026-12-23 10:00:07.000 UTC [12] FATAL:  password authentication failed for user \"ctrack_app\"",
        ];
        var entries = LogText.Entries("postgres", log.Select(l => new LogLine(DateTimeOffset.UtcNow, LogText.Clean(l)))).ToList();
        var text = string.Join("\n", entries.Select(e => $"{e.Level}: {e.Text}"));
        foreach (var secret in new[] { "Lekarna", "Kranj", "4250" }) Assert.DoesNotContain(secret, text);
        foreach (var kept in new[]
        {
            "info: database system is ready", "error: duplicate key value violates unique constraint \"payees_name_key\"", "debug: (3 more lines hidden",
            "relation \"entries\" violates check constraint \"entries_amount_minor_check\"", "invalid input syntax for type uuid: (hidden)", "info: duration: 1200.500 ms\n",
            "error: password authentication failed for user \"ctrack_app\"", "info: PostgreSQL Database directory",
        }) Assert.Contains(kept, text);
    }

    [Fact]
    public void What_a_service_logs_shows_no_values_or_secrets()
    {
        string[] log =
        [
            "fail: Microsoft.AspNetCore.Diagnostics.DeveloperExceptionPageMiddleware[1]",
            "      An unhandled exception has occurred while executing the request.",
            "      Npgsql.PostgresException (0x80004005): 22P02: invalid input syntax for type numeric: \"Lekarna",
            "      Kranj\"",
            "         at Npgsql.Internal.NpgsqlConnector.ReadMessageLong(Boolean async, DataRowLoadingMode mode)",
            "       ---> System.FormatException: The input string '4250' was not in a correct format.",
            "        Exception data:",
            "          Severity: ERROR",
            "          MessageText: invalid input syntax for type numeric: \"Lekarna\"",
            "          Detail: Key (name)=(Lekarna) already exists.",
            "          ConstraintName: payees_name_key",
            "info: Ctrack.Worker.JobRunner[0]",
            "      GET https://example.com/x?search=Lekarna&code=4250 Password=Lekarna; authorization: Bearer Lekarna",
            "Unhandled exception. System.ArgumentException: Lekarna's \"x\" (Parameter 'x')",
            "Actual value was 4250.",
            "   at Ctrack.Migrator.Migrations.<ApplyAsync>d__0.MoveNext()",
            "applied 0025_admin_operations.sql",
            "The backup failed: IOException",
            "Backup ready, 12 bytes.",
        ];
        var entries = LogText.Entries("api", log.Select(l => new LogLine(DateTimeOffset.UtcNow, LogText.Clean(l)))).ToList();
        var text = string.Join("\n", entries.Select(e => $"{e.Level}: {e.Text}"));
        // An apostrophe in the middle of a word is no quote; what stands before one stays.
        foreach (var secret in new[] { "Kranj", "4250", "=Lekarna", "\"Lekarna", "(Lekarna", "Bearer" }) Assert.DoesNotContain(secret, text);
        foreach (var kept in new[]
        {
            "error: Microsoft.AspNetCore.Diagnostics", "NpgsqlConnector.ReadMessageLong(", "ConstraintName: payees_name_key", "The input string (hidden) was not", "https://example.com/x?(hidden)",
            "error: Unhandled exception. System.ArgumentException", "Migrations.<ApplyAsync>d__0.MoveNext()", "info: applied 0025_admin_operations.sql", "info: The backup failed: IOException", "info: Backup ready",
        }) Assert.Contains(kept, text);
    }

    [Theory]
    [InlineData("GET /api/barcodes/3838800012345 failed", "GET /api/barcodes/(hidden) failed")]
    [InlineData("GET https://world.openfoodfacts.org/api/v2/product/3838800012345.json", "GET https://world.openfoodfacts.org/api/v2/product/(hidden).json")]
    [InlineData("no user ana.novak+x@example.co.uk here", "no user (hidden) here")]
    [InlineData("/x/ana%40example.com/y", "/x/(hidden)/y")]
    [InlineData("paid to SI56192001234567892.", "paid to (hidden).")]
    [InlineData("paid to SI56 1920 0123 4567 892 today", "paid to (hidden) today")]
    [InlineData("sent ctra_Ab-1_x and ctrb_9Zz", "sent (hidden) and (hidden)")]
    [InlineData("GET https://ana:pa/ss@w@host.example/path", "GET https://(hidden)@host.example/path")]
    [InlineData("read tcp 172.18.0.7:443->203.0.113.9:5555: i/o timeout", "read tcp 172.18.0.7:443->(hidden):5555: i/o timeout")]
    [InlineData("from 2001:db8::7 to ::1 and [fd00::2]:80", "from (hidden) to ::1 and [fd00::2]:80")]
    // What an admin needs stays.
    [InlineData("dial tcp 172.18.0.5:8080: connect: connection refused", "dial tcp 172.18.0.5:8080: connect: connection refused")]
    [InlineData("at 10:20:30 on 2026-12-23, entry 6b1f0c1e-1111-4222-8333-123456789012, Npgsql 10.0.1", "at 10:20:30 on 2026-12-23, entry 6b1f0c1e-1111-4222-8333-123456789012, Npgsql 10.0.1")]
    [InlineData("Now listening on: http://[::]:8080", "Now listening on: http://[::]:8080")]
    [InlineData("GET /api/entries/12345678-1111-4222-8333-123456789012", "GET /api/entries/12345678-1111-4222-8333-123456789012")]
    public void Who_someone_is_and_what_they_buy_is_hidden(string raw, string clean) => Assert.Equal(clean, LogText.Secrets(raw));

    [Theory]
    [InlineData("\u001b[31mred\u001b[0m", "red")]
    [InlineData("\u001b]0;title\u0007text\u001b(B", "text")]
    [InlineData("\u001b]8;;https://x\u001b\\link", "link")]
    [InlineData("a\u0000b\u0008c\rd\u009b1mе", "abcd1mе")]
    [InlineData("a\u202egnp.exe\u2066", "agnp.exe")]
    [InlineData("tab\tstays <script>", "tab\tstays <script>")]
    public void Terminal_codes_go(string raw, string clean) => Assert.Equal(clean, LogText.Clean(raw));

    /// <summary>Gives a few bytes at a time, as a slow connection would.</summary>
    private sealed class Dribble(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => base.ReadAsync(buffer[..Math.Min(buffer.Length, Length > 10_000 ? 9000 : 7)], ct);
    }
}
