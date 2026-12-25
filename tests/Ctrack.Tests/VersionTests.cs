using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ctrack.BackupAgent;
using Ctrack.Core;
using Ctrack.Migrator;
using Ctrack.ReceiptAgent;
using Ctrack.Versions;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>
/// Which builds work together (docs/versions.md). What compatibility.json promises for programs that are out there is tried here with
/// what those programs really send: tests/contracts, taken from their source.
/// </summary>
public class VersionTests
{
    private static string Repo(params string[] path)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "compatibility.json"))) return Path.Combine([dir.FullName, .. path]);
        throw new DirectoryNotFoundException("The repository was not found above " + AppContext.BaseDirectory);
    }

    private static readonly Compatibility Rules = Compatibility.Current;

    private static Compatibility With(string agent, Func<AgentRule, AgentRule> change) =>
        Rules with { Agents = Rules.Agents.ToDictionary(a => a.Key, a => a.Key == agent ? change(a.Value) : a.Value) };

    // ---------- the file ----------

    [Fact]
    public void Every_number_in_the_file_makes_sense()
    {
        Assert.Equal([Compatibility.OcrAgent, Compatibility.BackupAgent, Compatibility.BankAgent], Rules.Agents.Keys);
        Assert.Equal(1, Rules.Copies.Format);
        foreach (var rule in Rules.Agents.Values)
        {
            Assert.NotNull(rule.Count(rule.OldestThatWorks));
            Assert.True(rule.Count(rule.Recommended) >= rule.Count(rule.OldestThatWorks));
            Assert.True(rule.NeedsServer is 0 or >= Build.First);
        }
        Assert.Equal(Build.Dev, Build.Text); // tests run on a build that wasn't published
        Assert.Matches("^[0-9]{4}_[a-z_]+[.]sql$", Schema.Newest);
        Assert.Equal(Directory.GetFiles(Repo("db", "migrations"), "*.sql").Select(Path.GetFileName).Max(StringComparer.Ordinal), Schema.Newest);
    }

    [Fact]
    public void Builds_are_judged_by_their_place_in_the_line()
    {
        var rule = new AgentRule("Agent", "0.2.0", "105", "is better", 0, ["0.1.0", "0.2.0", "0.3.0"]);
        Assert.Equal(Fit.UpdateNeeded, rule.Judge("0.1.0", 110));
        foreach (var old in new[] { "0.2.0", "0.3.0", "101", "104" }) Assert.Equal(Fit.UpdateAvailable, rule.Judge(old, 110));
        foreach (var good in new[] { "105", "999", Build.Dev }) Assert.Equal(Fit.UpToDate, rule.Judge(good, 110));
        // Nobody is sent to look for a build that isn't there yet.
        Assert.Equal(Fit.UpToDate, rule.Judge("0.3.0", 0));
        Assert.Equal(Fit.UpToDate, rule.Judge("0.3.0", 104));
        Assert.Equal(Fit.UpdateAvailable, rule.Judge("0.3.0", null));
        // A text nobody knows is never a reason to refuse.
        foreach (var odd in new[] { null, "", "100", "-5", "1.0.0", "105 ", "٣" }) Assert.Equal(Fit.Unknown, rule.Judge(odd, 110));
        Assert.Equal(Fit.UpdateNeeded, (rule with { OldestThatWorks = "105" }).Judge("104", 110));

        Assert.Equal("build 105", Build.Name("105"));
        Assert.Equal("version 0.3.0", Build.Name("0.3.0"));
        Assert.Equal("development build", Build.Name("dev"));
    }

    [Fact]
    public void A_program_says_when_the_server_is_too_old_for_it()
    {
        Assert.Null(Compatibility.ServerProblem(null, 0)); // servers from before the numbers don't say theirs
        Assert.Null(Compatibility.ServerProblem("105", 105));
        Assert.Null(Compatibility.ServerProblem(Build.Dev, 105));
        Assert.Contains("build 101", Compatibility.ServerProblem("101", 105));
        Assert.Contains("from before build 101", Compatibility.ServerProblem(null, 105));
    }

    /// <summary>The table people read must be the file the server goes by.</summary>
    [Fact]
    public void The_table_in_the_docs_is_the_one_in_the_file()
    {
        var doc = File.ReadAllText(Repo("docs", "versions.md"));
        foreach (var r in Rules.Agents.Values)
            Assert.Contains($"| {r.Name} | {Build.Name(r.OldestThatWorks)} | {Build.Name(r.Recommended)}: {r.Why} | {(r.NeedsServer == 0 ? "any" : Build.Name($"{r.NeedsServer}"))} |", doc);
        Assert.Contains($"| Backups, format | {Rules.Copies.Format} |", doc);
    }

    // ---------- what is out there keeps working ----------

    public static TheoryData<string, string> Promised()
    {
        var data = new TheoryData<string, string>();
        foreach (var (agent, rule) in Compatibility.Current.Agents)
        {
            // Every published text that is said to work, and the oldest build with a number.
            foreach (var version in rule.Before101.Where(v => rule.Count(v) >= rule.Count(rule.OldestThatWorks))) data.Add(agent, version);
            if (rule.Count(rule.OldestThatWorks) >= Build.First) data.Add(agent, rule.OldestThatWorks);
            // And what else was recorded since.
            foreach (var file in Directory.GetFiles(Repo("tests", "contracts", agent), "*.json").Select(f => Path.GetFileNameWithoutExtension(f)))
                if (rule.Count(file) >= Math.Max(Build.First, rule.Count(rule.OldestThatWorks) + 1 ?? 0)) data.Add(agent, file);
        }
        return data;
    }

    /// <summary>
    /// Plays what a published program sends, and looks for everything it reads in the answers. When this fails, a change broke
    /// programs on people's computers: keep the old form too, or raise "oldestThatWorks" (docs/versions.md).
    /// </summary>
    [Theory, MemberData(nameof(Promised))]
    public async Task A_build_that_is_said_to_work_does(string agent, string version)
    {
        var file = Repo("tests", "contracts", agent, version + ".json");
        Assert.True(File.Exists(file), $"compatibility.json says {agent} {version} works, but there is no recording of what it sends: {file}");
        if (TestDatabase.SuperConnectionString is null) return;
        using var contract = JsonDocument.Parse(File.ReadAllText(file));
        await using var api = new ApiFactory(await TestDatabase.CreateAsync(), new Dictionary<string, string?> { ["Plugins:HoldSeconds"] = "0" });
        var ana = await api.UserAsync("ana");
        var a = api.As(ana);
        var (backup, bank) = (agent == Compatibility.BackupAgent, agent == Compatibility.BankAgent);
        Task<JsonElement>? page = null;
        if (bank)
        {
            await Q.Exec(api.Db.ConnectionString("super"), null, "insert into app.plugins (id) values ('bank')");
            Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync("/api/plugins/bank", new { allow = Ctrack.Plugins.Plugin.Find("bank")!.May, runs = "computer" })).StatusCode);
        }
        var values = new Dictionary<string, string>
        {
            ["{code}"] = (await a.PostJsonAsync(bank ? "/api/plugins/bank/computer" : backup ? "/api/backups/pairing" : "/api/agents/pairing", new { name = "PC" })).GetProperty("code").GetString()!,
        };
        string Fill(string text) => values.Aggregate(text, (t, v) => t.Replace(v.Key, v.Value));

        var program = api.CreateClient();
        program.DefaultRequestHeaders.UserAgent.ParseAdd(contract.RootElement.GetProperty("userAgent").GetString());
        program.DefaultRequestHeaders.Add("X-Agent-Version", contract.RootElement.GetProperty("version").GetString());
        var scans = new List<Guid>();
        foreach (var step in contract.RootElement.GetProperty("steps").EnumerateArray())
        {
            var call = step.GetProperty("call").GetString()!;
            var (method, path) = (call.Split(' ')[0], Fill(call.Split(' ')[1]));
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (step.TryGetProperty("body", out var body)) request.Content = new StringContent(Fill(body.GetRawText()), Encoding.UTF8, "application/json");
            using var response = await program.SendAsync(request);
            Assert.True((int)response.StatusCode == step.GetProperty("status").GetInt32(), $"{call}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");

            if (step.TryGetProperty("answer", out var expected))
            {
                var answer = await response.JsonAsync();
                Has(expected, answer, call);
                if (bank && answer.TryGetProperty("ask", out _)) values["{questionId}"] = answer.Id().ToString();
                if (answer.TryGetProperty("scanId", out var scan)) values["{scanId}"] = scan.GetString()!;
                if (answer.TryGetProperty("token", out var token))
                {
                    program.DefaultRequestHeaders.Add("Authorization", "Bearer " + token.GetString());
                    if (bank)
                    {
                        // Heard of once, then somebody opens the page, which asks the computer.
                        Assert.Equal(HttpStatusCode.NoContent, (await program.PostAsJsonAsync("/agent/plugin/next", new { })).StatusCode);
                        page = a.GetJsonAsync("/api/plugins/bank/pages/main");
                        for (var i = 0; i < 100 && await Q.Scalar<long>(api.Db.ConnectionString("super"), null, "select count(*) from app.plugin_questions") == 0; i++) await Task.Delay(50);
                        continue;
                    }
                    var id = answer.GetProperty("agentId").GetGuid();
                    if (backup)
                    {
                        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/backups/{id}",
                            new { name = "PC", folder = "/home/ana/b", every = "week", weekday = 6, monthDay = 1, at = "21:30", keepLast = 5, keepMonths = 6, paused = false })).StatusCode);
                        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/api/backups/{id}/now", new { })).StatusCode);
                    }
                    else
                    {
                        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/agents/{id}/settings",
                            new { pollSeconds = 5, maxImageSide = 1600, threads = 2, contextSize = 8192, paused = false })).StatusCode);
                        for (var i = 0; i < 2; i++) scans.Add((await CommunityAgentTests.UploadAsync(api, ana)).Id);
                    }
                }
            }
            if (step.TryGetProperty("zip", out var entry))
            {
                // CopyStore: the size is announced, the checksum fits, and it is a ZIP with this file in it.
                var bytes = await response.Content.ReadAsByteArrayAsync();
                Assert.Equal(bytes.Length, response.Content.Headers.ContentLength);
                Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), response.Headers.GetValues("X-Content-SHA256").Single());
                using var zip = new ZipArchive(new MemoryStream(bytes));
                Assert.NotNull(zip.GetEntry(entry.GetString()!));
                using var manifest = new StreamReader(zip.GetEntry(CopyManifest.FileName)!.Open());
                var made = CopyManifest.Parse(await manifest.ReadToEndAsync());
                Assert.Equal(("person", Build.Text, Schema.Newest), (made.Kind, made.ServerBuild, made.NewestMigration));
            }
        }

        if (page is not null)
        {
            Assert.Equal("Bank", (await page).GetProperty("title").GetString());
            var computer = (await a.GetJsonAsync("/api/plugins")).EnumerateArray().Single().GetProperty("computer");
            Assert.Equal((version, "ok", true), (computer.GetProperty("version").GetString(), computer.GetProperty("fit").GetProperty("state").GetString(), computer.GetProperty("online").GetBoolean()));
            return;
        }

        // And its owner sees what came of it.
        var row = (await a.GetJsonAsync(backup ? "/api/backups" : "/api/agents")).EnumerateArray().Single();
        Assert.Equal(version, row.GetProperty("version").GetString());
        Assert.NotEqual("needed", row.GetProperty("fit").GetProperty("state").GetString());
        if (backup) Assert.Equal(["network", null], row.GetProperty("runs").EnumerateArray().Select(r => r.GetProperty("error").GetString()));
        else
        {
            var states = new List<string>();
            foreach (var id in scans) states.Add((await a.GetJsonAsync($"/api/receipts/scans/{id}")).GetProperty("status").GetString()!);
            Assert.Equal(["failed", "read"], states.Order());
        }
    }

    private static void Has(JsonElement expected, JsonElement answer, string where)
    {
        foreach (var field in expected.EnumerateObject())
        {
            Assert.True(answer.TryGetProperty(field.Name, out var value), $"{where}: \"{field.Name}\" is missing in the answer");
            var name = $"{where}: {field.Name}";
            if (field.Value.ValueKind == JsonValueKind.Object) { Has(field.Value, value, name); continue; }
            Assert.True(field.Value.GetString() switch
            {
                "guid" => value.ValueKind == JsonValueKind.String && value.TryGetGuid(out _),
                "text" => value.ValueKind == JsonValueKind.String,
                "int" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
                "bool" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "base64" => value.ValueKind == JsonValueKind.String && value.TryGetBytesFromBase64(out _),
                var other => throw new InvalidDataException($"{name}: unknown kind {other}"),
            }, $"{name} is {value.GetRawText()[..Math.Min(60, value.GetRawText().Length)]}");
        }
    }

    // ---------- too old ----------

    [Fact]
    public async Task A_receipt_agent_that_is_too_old_is_told_so_and_no_receipt_is_lost()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync(), rules: With(Compatibility.OcrAgent, r => r with { OldestThatWorks = "103", Recommended = "103" }));
        var ana = await api.UserAsync("ana");
        var a = api.As(ana);
        var code = (await a.PostJsonAsync("/api/agents/pairing", new { name = "PC" })).GetProperty("code").GetString()!;
        HttpClient Program(string version, string? token = null)
        {
            var client = api.CreateClient();
            client.DefaultRequestHeaders.Add("X-Agent-Version", version);
            if (token is not null) client.DefaultRequestHeaders.Add("Authorization", "Bearer " + token);
            return client;
        }

        // Refused before the code is used up: the new program can still be paired with it.
        Assert.Equal(HttpStatusCode.UpgradeRequired, (await Program("0.3.0").PostAsJsonAsync("/agent/pair", new { code, name = "PC" })).StatusCode);
        var (_, token) = await new CtrackClient(api.CreateClient(), null).PairAsync(code, "PC");
        var (first, second) = ((await CommunityAgentTests.UploadAsync(api, ana)).Id, (await CommunityAgentTests.UploadAsync(api, ana)).Id);

        // One receipt was handed out before the server was updated. Its result still counts.
        var taken = (await new CtrackClient(api.CreateClient(), token).NextAsync())!.ScanId;
        var old = Program("0.3.0", token);
        var refused = await old.PostAsJsonAsync("/agent/heartbeat", new { state = "idle" });
        Assert.Equal(HttpStatusCode.UpgradeRequired, refused.StatusCode);
        Assert.Equal($"This program is too old for the server. Install build 103 or later: {Rules.Releases}", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString());
        Assert.Equal(HttpStatusCode.UpgradeRequired, (await old.GetAsync("/agent/jobs/next")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await old.PostAsJsonAsync($"/agent/jobs/{taken}/result", new { store = "Lipa", lines = Array.Empty<object>() })).StatusCode);
        Assert.Equal("read", (await a.GetJsonAsync($"/api/receipts/scans/{taken}")).GetProperty("status").GetString());
        Assert.Equal("pending", (await a.GetJsonAsync($"/api/receipts/scans/{(taken == first ? second : first)}")).GetProperty("status").GetString());

        // In the app: it is there, and too old.
        var row = (await a.GetJsonAsync("/api/agents")).EnumerateArray().Single();
        Assert.True(row.GetProperty("online").GetBoolean());
        var fit = row.GetProperty("fit");
        Assert.Equal(("needed", "version 0.3.0", Rules.Releases), (fit.GetProperty("state").GetString(), fit.GetProperty("build").GetString(), fit.GetProperty("link").GetString()));
        Assert.Contains("Install build 103 or later", fit.GetProperty("hint").GetString());
        // A stranger learns nothing, not even that it is too old.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Program("0.3.0", "ctra_wrong").GetAsync("/agent/jobs/next")).StatusCode);

        // Updated, it goes on where it was.
        Assert.NotNull(await new CtrackClient(api.CreateClient(), token).NextAsync());
        Assert.Equal("ok", (await a.GetJsonAsync("/api/agents")).EnumerateArray().Single().GetProperty("fit").GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_backup_program_that_is_too_old_makes_no_copy_and_the_app_says_why()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync(), rules: With(Compatibility.BackupAgent, r => r with { OldestThatWorks = "103", Recommended = "103" }));
        var a = api.As(await api.UserAsync("ana"));
        var token = await new BackupClient(api.CreateClient(), null).PairAsync((await a.PostJsonAsync("/api/backups/pairing", new { name = "PC" })).GetProperty("code").GetString()!, "PC", default);
        var old = api.CreateClient();
        old.DefaultRequestHeaders.Add("X-Agent-Version", "0.1.0");
        old.DefaultRequestHeaders.Add("Authorization", "Bearer " + token);
        foreach (var path in new[] { "heartbeat", "prepare" })
            Assert.Equal(HttpStatusCode.UpgradeRequired, (await old.PostAsJsonAsync($"/agent/backup/{path}", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.UpgradeRequired, (await old.GetAsync("/agent/backup/download")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await old.PostAsJsonAsync("/agent/backup/runs", new { error = "server" })).StatusCode); // what went before is still told
        var row = (await a.GetJsonAsync("/api/backups")).EnumerateArray().Single();
        Assert.Equal("needed", row.GetProperty("fit").GetProperty("state").GetString());
        // The warnings there are already come by themselves: nothing newer than the schedule allows.
        await Q.Exec(api.Db.ConnectionString("super"), null, "update app.backup_agents set created_at = now() - interval '4 days'");
        Assert.True((await a.GetJsonAsync("/api/backups")).EnumerateArray().Single().GetProperty("late").GetBoolean());
    }

    /// <summary>Answers like a server of any age.</summary>
    private sealed class OtherServer : HttpMessageHandler
    {
        public string? Build;
        public string? TooOld;
        public int Jobs;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            HttpResponseMessage answer;
            var path = request.RequestUri!.AbsolutePath;
            if (TooOld is not null) answer = new(HttpStatusCode.UpgradeRequired) { Content = new StringContent(TooOld) };
            else if (path.EndsWith("/jobs/next")) { Jobs++; answer = new(HttpStatusCode.NoContent); }
            else if (path.EndsWith("/agent/heartbeat")) answer = new(HttpStatusCode.OK) { Content = JsonContent.Create(new { settingsVersion = 1, settings = new { pollSeconds = 2 } }) };
            else answer = new(HttpStatusCode.OK) { Content = JsonContent.Create(new { system = false, every = "day", weekday = 1, monthDay = 1, at = "03:00", keepLast = 3, keepMonths = 0, paused = false }) };
            if (Build is not null) answer.Headers.Add(Compatibility.ServerHeader, Build);
            return Task.FromResult(answer);
        }
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(50);
        Assert.True(done());
    }

    [Fact]
    public async Task The_receipt_agent_says_what_is_too_old_and_goes_on_by_itself()
    {
        var dir = Directory.CreateTempSubdirectory("ctrack-version-").FullName;
        var server = new OtherServer { Build = "101" };
        var host = new CommunityAgentTests.FakeHost();
        var log = new StringWriter();
        using var client = new CtrackClient(new HttpClient(server) { BaseAddress = new Uri("http://localhost/") }, "ctra_x") { NeedsServer = 105 };
        var runner = new AgentRunner(client, host, AgentConfig.Load(Path.Combine(dir, "agent.json")), log) { RetryDelay = TimeSpan.FromMilliseconds(100) };
        using var stop = new CancellationTokenSource();
        var run = runner.StartAndRunAsync(stop.Token);

        await UntilAsync(() => AgentStatusFile.Read(dir) is { State: AgentRunner.WrongBuild });
        Assert.StartsWith("The server is older than this program needs (it is build 101, and has to be build 105 or newer)", AgentStatusFile.Read(dir)!.LastError);
        Assert.Equal((0, 0), (server.Jobs, host.Applied)); // it takes no receipts, and doesn't load the model for nothing
        // Now the other way round, with an answer in one line, then with one that isn't for reading.
        server.TooOld = """{"error":"too_old","message":"Get build 107."}""";
        await UntilAsync(() => AgentStatusFile.Read(dir) is { LastError: "Get build 107." });
        server.TooOld = "<html>";
        await UntilAsync(() => AgentStatusFile.Read(dir)?.LastError == Rules.TooOld(Compatibility.OcrAgent));
        // Somebody updated it.
        (server.TooOld, server.Build) = (null, "105");
        await UntilAsync(() => server.Jobs > 0 && AgentStatusFile.Read(dir) is { State: "idle", Connection: "connected", LastError: null });
        Assert.Equal(1, host.Applied);
        stop.Cancel();
        await run;
        Assert.Contains("Get build 107.", log.ToString());
        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public async Task The_backup_program_says_what_is_too_old_and_goes_on_by_itself()
    {
        var dir = Directory.CreateTempSubdirectory("ctrack-version-").FullName;
        var server = new OtherServer { TooOld = """{"message":"Get build 107."}""" };
        var log = new StringWriter();
        using var client = new BackupClient(new HttpClient(server) { BaseAddress = new Uri("http://localhost/") }, "ctrb_x") { NeedsServer = 105 };
        using var stop = new CancellationTokenSource();
        var run = new BackupRunner(client, new BackupConfig(), dir, log) { Interval = TimeSpan.FromMilliseconds(20) }.RunAsync(stop.Token);
        await UntilAsync(() => log.ToString().Contains("Get build 107. No copies are made until then."));
        server.TooOld = null;
        await UntilAsync(() => log.ToString().Contains("from before build 101"));
        await Task.Delay(200);
        Assert.Equal(2, log.ToString().Split("No copies are made").Length - 1); // each said once, not at every try
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Directory.Delete(dir, recursive: true);
    }

    // ---------- copies ----------

    [Fact]
    public void A_copy_says_which_server_it_needs()
    {
        var copy = new CopyManifest(1, "server", "107", "0032_build_numbers.sql", DateTimeOffset.UnixEpoch);
        Assert.Equal(copy, CopyManifest.Parse(copy.ToJson()));
        Assert.DoesNotContain('\n', copy.ToJson());
        Assert.Null(copy.Problem("0032_build_numbers.sql", 1));
        Assert.Null(copy.Problem("0040_x.sql", 2)); // an older copy in a newer server: the migrations do the rest
        Assert.Contains("needs server build 107 or newer", copy.Problem("0031_x.sql", 1));
        Assert.Contains("newer format", (copy with { Format = 2 }).Problem("0032_build_numbers.sql", 1));
        Assert.Contains("needs a newer server", (copy with { ServerBuild = "dev" }).Problem("0031_x.sql", 1));
        foreach (var other in new[] { "{}", "", "[]", "null", "{\"format\":0}" }) Assert.Throws<JsonException>(() => CopyManifest.Parse(other));
    }

    [Fact]
    public async Task Going_back_to_an_older_server_is_noted_not_refused()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        await Q.Exec(db.ConnectionString("super"), null, "insert into public.schema_migrations (name) values ('9999_later.sql')");
        var log = new StringWriter();
        Assert.Empty(await Migrations.ApplyAsync(db.ConnectionString("super"), Repo("db", "migrations"), log));
        Assert.Contains($"the database is newer (9999_later.sql) than this server knows ({Schema.Newest})", log.ToString());
        await using var data = NpgsqlDataSource.Create(db.ConnectionString("super"));
        Assert.Equal("9999_later.sql", await Migrations.NewestAsync(data, default));
    }

    // ---------- who may know ----------

    [Fact]
    public async Task The_servers_build_is_for_people_who_are_signed_in()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        Assert.Equal("development build", (await api.As(await api.UserAsync("ana")).GetJsonAsync("/api/version")).GetProperty("build").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.CreateClient().GetAsync("/api/version")).StatusCode);
        var health = await api.CreateClient().GetAsync("/health");
        Assert.False(health.Headers.Contains(Compatibility.ServerHeader));
        Assert.DoesNotContain("build", await health.Content.ReadAsStringAsync());
        Assert.False((await api.CreateClient().GetAsync("/agent/jobs/next")).Headers.Contains(Compatibility.ServerHeader));
    }

    /// <summary>The console counts computers per build. It can't tell whose they are, and a program can't tell it anything else.</summary>
    [Fact]
    public async Task The_console_sees_sums_of_builds_only()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var (super, admin) = (api.Db.ConnectionString("super"), api.Db.ConnectionString("ctrack_admin"));
        var ana = await api.UserAsync("ana");
        await Q.Exec(super, null, $"""
            insert into app.ocr_agents (owner_id, name, token_hash, version, last_seen_at, revoked_at) values
              ('{ana}', 'Ana''s PC', '\x01', '0.2.0', now(), null), ('{ana}', 'b', '\x02', '0.2.0', now(), null), ('{ana}', 'c', '\x03', 'Ana earns 1250', now(), null),
              ('{ana}', 'd', '\x04', '105', now() - interval '40 days', null), ('{ana}', 'e', '\x05', '106', now(), now());
            insert into app.backup_agents (owner_id, name, token_hash, version, last_heartbeat_at) values ('{ana}', 'f', '\x06', '107', now()), (null, 'NAS', '\x07', '107', now())
            """);
        Assert.Equal("backup-agent 107 2; ocr-agent - 1; ocr-agent 0.2.0 2",
            await Q.Scalar<string>(admin, null, "select string_agg(r_agent || ' ' || coalesce(r_version, '-') || ' ' || r_computers, '; ' order by r_agent, r_version nulls first) from app.agent_builds()"));
        foreach (var role in new[] { "ctrack_app", "ctrack_worker" })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(api.Db.ConnectionString(role), null, "select * from app.agent_builds()"))).SqlState);
        foreach (var sql in new[] { "select version from app.ocr_agents", "select status from app.backup_agents" })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(admin, null, sql))).SqlState);
        Assert.Equal("NAS", await Q.Scalar<string>(admin, null, "select string_agg(name, ',') from app.backup_agents"));
    }
}
