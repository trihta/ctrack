using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ctrack.ReceiptAgent;
using Npgsql;
using OpenCvSharp;

namespace Ctrack.Tests;

/// <summary>Communities and the local receipt agent, over HTTP against a real PostgreSQL.</summary>
public class CommunityAgentTests
{
    private static async Task<ApiFactory> StartAsync() => new(await TestDatabase.CreateAsync());

    private static async Task<Guid> JoinAsync(ApiFactory api, Guid admin, Guid community, Guid user, string email, string role = "member")
    {
        await api.As(admin).PostJsonAsync($"/api/communities/{community}/invites", new { email, role });
        var invite = (await api.As(user).GetJsonAsync("/api/invitations")).EnumerateArray().Single(i => i.GetProperty("communityId").GetGuid() == community);
        await api.As(user).PostJsonAsync($"/api/invitations/{invite.Id()}/accept", new { });
        return invite.Id();
    }

    [Fact]
    public async Task Community_shares_accounts_and_records_with_its_members_only()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka, eve) = (await api.UserAsync("ana"), await api.UserAsync("luka"), await api.UserAsync("eve"));
        var a = api.As(ana);

        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await a.PostJsonAsync($"/api/communities/{home}/invites", new { email = "luka@example.com", role = "member" });

        // Luka sees the invitation with the community's name before joining, but nothing else yet.
        var invites = (await api.As(luka).GetJsonAsync("/api/invitations")).EnumerateArray().ToList();
        Assert.Equal("Home", invites.Single().GetProperty("communityName").GetString());
        Assert.Empty((await api.As(luka).GetJsonAsync("/api/communities")).EnumerateArray());

        // Eve cannot accept someone else's invitation.
        Assert.Equal(HttpStatusCode.Forbidden, (await api.As(eve).PostAsJsonAsync($"/api/invitations/{invites[0].Id()}/accept", new { })).StatusCode);

        await api.As(luka).PostJsonAsync($"/api/invitations/{invites[0].Id()}/accept", new { });
        var communities = (await api.As(luka).GetJsonAsync("/api/communities")).EnumerateArray().ToList();
        Assert.Equal("member", communities.Single().GetProperty("myRole").GetString());
        Assert.Equal(2, communities.Single().GetProperty("members").GetArrayLength());

        // Shared account and pantry product; a private account stays private.
        var joint = (await a.PostJsonAsync("/api/accounts", new { name = "Joint", communityId = home })).Id();
        await a.PostJsonAsync("/api/accounts", new { name = "My salary" });
        await a.PostJsonAsync("/api/products", new { name = "Milk", unit = "l", trackMode = "stock", communityId = home });

        var lukaAccounts = (await api.As(luka).GetJsonAsync("/api/accounts")).EnumerateArray().ToList();
        Assert.Equal("Joint", lukaAccounts.Single().GetProperty("name").GetString());
        Assert.Equal("contributor", lukaAccounts.Single().GetProperty("role").GetString());
        Assert.Single((await api.As(luka).GetJsonAsync("/api/products")).EnumerateArray());
        Assert.Empty((await api.As(eve).GetJsonAsync("/api/accounts")).EnumerateArray());

        // Luka can add an expense to the shared account; per-entry privacy still holds for Ana.
        await api.As(luka).PostJsonAsync("/api/entries", new { accountId = joint, kind = "expense", occurredOn = "2026-12-20", amountMinor = 4500, visibility = "amount_only", payee = "Gift shop", note = "for Ana" });
        var anaView = (await a.GetJsonAsync($"/api/accounts/{joint}/entries?month=2026-12")).EnumerateArray().Single();
        Assert.Equal(4500, anaView.GetProperty("amountMinor").GetInt64());
        Assert.Equal(JsonValueKind.Null, anaView.GetProperty("details").ValueKind);

        // Leaving removes access.
        Assert.Equal(HttpStatusCode.NoContent, (await api.As(luka).DeleteAsync($"/api/communities/{home}/members/{luka}")).StatusCode);
        Assert.Empty((await api.As(luka).GetJsonAsync("/api/accounts")).EnumerateArray());
        Assert.Empty((await api.As(luka).GetJsonAsync("/api/products")).EnumerateArray());

        // The owner cannot be removed.
        Assert.Equal(HttpStatusCode.NotFound, (await a.DeleteAsync($"/api/communities/{home}/members/{ana}")).StatusCode);
    }

    [Fact]
    public async Task Local_agent_pairs_reads_scans_for_owner_and_shared_community_and_can_be_revoked()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka, eve) = (await api.UserAsync("ana"), await api.UserAsync("luka"), await api.UserAsync("eve"));
        var a = api.As(ana);
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await JoinAsync(api, ana, home, luka, "luka@example.com");

        // Pairing: Ana gets a code in the app, the agent exchanges it for its own token.
        var code = (await a.PostJsonAsync("/api/agents/pairing", new { name = "Ana's PC" })).GetProperty("code").GetString()!;
        var (agentId, token) = await new CtrackClient(api.CreateClient(), null).PairAsync(code.ToLowerInvariant(), "Ana's PC");
        Assert.StartsWith("ctra_", token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new CtrackClient(api.CreateClient(), null).PairAsync(code, "again"));
        Assert.Equal("agent", (await a.GetJsonAsync("/api/preferences")).GetProperty("receiptReader").GetString());

        // Ana's scans go to her agent; Luka's go to the server until the agent is shared with him.
        Assert.Equal("agent", (await UploadAsync(api, ana)).Reader);
        Assert.Equal("server", (await UploadAsync(api, luka)).Reader);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await api.As(luka).PutAsJsonAsync("/api/preferences", new { receiptReader = "agent", receiptAgentId = agentId })).StatusCode);

        await a.PutAsJsonAsync($"/api/agents/{agentId}", new { name = "Ana's PC", communityId = home });
        Assert.Equal(HttpStatusCode.NoContent,
            (await api.As(luka).PutAsJsonAsync("/api/preferences", new { receiptReader = "agent", receiptAgentId = agentId })).StatusCode);
        var lukaScan = await UploadAsync(api, luka);
        Assert.Equal("agent", lukaScan.Reader);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await api.As(eve).PutAsJsonAsync("/api/preferences", new { receiptReader = "agent", receiptAgentId = agentId })).StatusCode);

        // The agent reads both queued scans with its (fake) local model.
        var agentClient = new CtrackClient(api.CreateClient(), token);
        var runner = new AgentRunner(agentClient, new FakeHost(), TempConfig(), TextWriter.Null);
        Assert.True(await runner.ProcessOnceAsync(CancellationToken.None));
        Assert.True(await runner.ProcessOnceAsync(CancellationToken.None));
        Assert.False(await runner.ProcessOnceAsync(CancellationToken.None));

        var read = await api.As(luka).GetJsonAsync($"/api/receipts/scans/{lukaScan.Id}");
        Assert.Equal("read", read.GetProperty("status").GetString());
        Assert.Equal("Mercator", read.GetProperty("result").GetProperty("store").GetString());
        Assert.Equal(259, read.GetProperty("result").GetProperty("lines")[0].GetProperty("totalMinor").GetInt64());

        // Revoked: the agent is locked out.
        await a.PostJsonAsync($"/api/agents/{agentId}/revoke", new { });
        await Assert.ThrowsAsync<AgentUnauthorizedException>(() => agentClient.NextAsync());
    }

    [Fact]
    public async Task Agent_reports_unreadable_images_as_failed_scans()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var ana = await api.UserAsync("ana");
        var code = (await api.As(ana).PostJsonAsync("/api/agents/pairing", new { })).GetProperty("code").GetString()!;
        var (_, token) = await new CtrackClient(api.CreateClient(), null).PairAsync(code, null);

        // A PNG header with no image data: uploads fine, but cannot be decoded.
        var scan = await UploadAsync(api, ana, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13]);
        await new AgentRunner(new CtrackClient(api.CreateClient(), token), new FakeHost(), TempConfig(), TextWriter.Null).ProcessOnceAsync(CancellationToken.None);
        var failed = await api.As(ana).GetJsonAsync($"/api/receipts/scans/{scan.Id}");
        Assert.Equal("failed", failed.GetProperty("status").GetString());
        Assert.StartsWith("Local agent:", failed.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Failed_scans_get_a_fixed_reason_not_the_librarys_message()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var ana = await api.UserAsync("ana");
        var code = (await api.As(ana).PostJsonAsync("/api/agents/pairing", new { })).GetProperty("code").GetString()!;
        var (_, token) = await new CtrackClient(api.CreateClient(), null).PairAsync(code, null);
        var scan = await UploadAsync(api, ana);
        await new AgentRunner(new CtrackClient(api.CreateClient(), token), new FakeHost(new OpenCvErrorModel()), TempConfig(), TextWriter.Null).ProcessOnceAsync(CancellationToken.None);
        var failed = await api.As(ana).GetJsonAsync($"/api/receipts/scans/{scan.Id}");
        Assert.Equal("Local agent: Reading failed (OpenCVException)", failed.GetProperty("error").GetString());
    }

    /// <summary>Fails with a real OpenCV error, whose message names source files and values.</summary>
    private sealed class OpenCvErrorModel : IReceiptModel
    {
        public Task<ReceiptResult> ReadAsync(byte[] jpeg, CancellationToken ct)
        {
            using var empty = new Mat();
            Cv2.CvtColor(empty, empty, ColorConversionCodes.BGR2GRAY);
            throw new InvalidOperationException("OpenCV took an empty picture");
        }
        public Task<DateOnly?> ReadDateAsync(byte[] jpeg, CancellationToken ct) => Task.FromResult<DateOnly?>(null);
    }

    [Fact]
    public void Agent_status_errors_never_quote_receipt_content()
    {
        var leaky = new System.Text.Json.JsonException("'TRGOVINA LIPA' total 16,62 is invalid after property name");
        var shown = Ctrack.ReceiptAgent.AgentRunner.Describe(leaky);
        Assert.DoesNotContain("LIPA", shown);
        Assert.DoesNotContain("16", shown);
        Assert.Equal("Reading failed (InvalidOperationException)",
            Ctrack.ReceiptAgent.AgentRunner.Describe(new InvalidOperationException("Milk 1,29")));
    }

    [Fact]
    public async Task Agent_pulls_settings_reports_status_and_can_be_paused()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var a = api.As(ana);
        var code = (await a.PostJsonAsync("/api/agents/pairing", new { name = "Ana's PC" })).GetProperty("code").GetString()!;
        var (agentId, token) = await new CtrackClient(api.CreateClient(), null).PairAsync(code, "Ana's PC");

        // Settings are validated and only the owner may change them.
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PutAsJsonAsync($"/api/agents/{agentId}/settings", new { pollSeconds = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.As(luka).PutAsJsonAsync($"/api/agents/{agentId}/settings", new { threads = 2 })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/agents/{agentId}/settings", new { threads = 4, maxImageSide = 1600 })).StatusCode);

        // The agent pulls them with its heartbeat and applies them (model restart with 4 threads).
        var host = new FakeHost();
        var runner = new AgentRunner(new CtrackClient(api.CreateClient(), token), host, TempConfig(), TextWriter.Null);
        await runner.HeartbeatAsync(CancellationToken.None, force: true);
        Assert.Equal(4, host.Last.Threads);
        Assert.Equal(1600, runner.MaxImageSide);

        // The app shows status and metrics.
        await UploadAsync(api, ana);
        Assert.True(await runner.ProcessOnceAsync(CancellationToken.None));
        await runner.HeartbeatAsync(CancellationToken.None, force: true);
        var agent = (await a.GetJsonAsync("/api/agents")).EnumerateArray().Single();
        Assert.True(agent.GetProperty("online").GetBoolean());
        Assert.Equal("idle", agent.GetProperty("status").GetProperty("state").GetString());
        Assert.Equal(1, agent.GetProperty("status").GetProperty("read").GetInt32());
        Assert.Equal("fake-model", agent.GetProperty("status").GetProperty("model").GetString());
        Assert.Equal(1, agent.GetProperty("stats").GetProperty("read24h").GetInt64());
        Assert.Equal(0, agent.GetProperty("stats").GetProperty("pending").GetInt64());

        // Paused: new uploads go to the server's reader and the agent takes nothing.
        await a.PutAsJsonAsync($"/api/agents/{agentId}/settings", new { paused = true });
        Assert.Equal("server", (await UploadAsync(api, ana)).Reader);
        await runner.HeartbeatAsync(CancellationToken.None, force: true);
        Assert.True(runner.Paused);
        Assert.False(await runner.ProcessOnceAsync(CancellationToken.None));
        Assert.Equal("paused", runner.State);
    }

    [Fact]
    public async Task Admin_cannot_read_communities_or_agents()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        var admin = db.ConnectionString("ctrack_admin");
        foreach (var table in new[] { "communities", "community_members", "community_invites", "ocr_agents", "ocr_agent_pairings", "user_preferences" })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => Q.Scalar<long>(admin, null, $"select count(*) from app.{table}"));
            Assert.Equal("42501", ex.SqlState);
        }
    }

    [Theory]
    [InlineData("""{"store":"MERCATOR D.D.","date":"2026-12-20","currency":"EUR","total":5.17,"lines":[{"text":"MLEKO 3,5% 1L","qty":2,"total":2.58},{"text":"KRUH","qty":1,"total":2.59}]}""")]
    [InlineData("""Here you go: ```json {"store":"MERCATOR D.D.","date":"20.12.2026","currency":"€","total":"5,17","lines":[{"text":"MLEKO 3,5% 1L","qty":2,"total":"2,58"},{"text":"KRUH","total":2.59}]} ```""")]
    public void Model_answers_are_parsed_into_minor_units(string content)
    {
        var r = LlamaReceiptModel.Parse(content);
        Assert.Equal("MERCATOR D.D.", r.Store);
        Assert.Equal(new DateOnly(2026, 12, 20), r.PurchasedOn);
        Assert.Equal("EUR", r.Currency);
        Assert.Equal(517, r.TotalMinor);
        Assert.Equal(new[] { new ResultLine("MLEKO 3,5% 1L", 2m, 258), new ResultLine("KRUH", 1m, 259) }, r.Lines);
    }

    [Theory]
    [InlineData("application/pdf")]
    [InlineData("image/heif")]
    public void Unsupported_formats_are_refused_with_a_reason(string contentType) =>
        Assert.Contains("not supported", Assert.Throws<NotSupportedException>(() => ImagePrep.Prepare([1, 2, 3], contentType, 1280)).Message);

    [Fact]
    public void Agent_log_writes_daily_files_and_keeps_two_weeks()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ctrack-log-" + Guid.NewGuid().ToString("N"));
        var day = new DateTime(2026, 12, 1, 9, 0, 0);
        var console = new StringWriter();
        using (var log = new AgentLog(console, dir, () => day))
        {
            for (var i = 0; i < 20; i++) { log.WriteLine($"line {i}"); day = day.AddDays(1); }
            log.Write("partial ");
            log.Write("line\n");
        }
        var files = Directory.GetFiles(dir, "agent-*.log").Select(Path.GetFileName).Order().ToList();
        Assert.Equal(AgentLog.KeepDays, files.Count);
        Assert.Equal("agent-2026-12-21.log", files[^1]);
        Assert.Contains("2026-12-21 09:00:00 partial line", File.ReadAllText(Path.Combine(dir, files[^1])));
        Assert.Contains("line 19", console.ToString());
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task Agent_keeps_retrying_when_the_server_is_unreachable()
    {
        var log = new StringWriter();
        var config = TempConfig();
        var runner = new AgentRunner(CtrackClient.For("http://127.0.0.1:9", "ctra_test"), new FakeHost(), config, log);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await runner.RunAsync(cts.Token); // must return quietly when stopped, not throw
        Assert.Equal("offline", runner.Connection);
        Assert.Contains("server not reachable", log.ToString());
    }

    [Fact]
    public void Malformed_and_oversized_photos_are_refused_without_decoding()
    {
        // Garbage, a truncated PNG, and a PNG whose header claims 50,000 x 50,000 pixels (a decompression bomb).
        Assert.Throws<FormatException>(() => ImagePrep.Prepare([1, 2, 3, 4, 5, 6, 7, 8], "image/png", 1280));

        using var image = new Mat(30, 40, MatType.CV_8UC3, Scalar.White);
        var png = image.ToBytes(".png");
        Assert.Throws<FormatException>(() => ImagePrep.Prepare(png[..40], "image/png", 1280));

        var bomb = (byte[])png.Clone();
        // IHDR data starts at byte 16: width, height (big-endian), then the chunk's CRC over type + data at 29.
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bomb.AsSpan(16), 50_000);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bomb.AsSpan(20), 50_000);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bomb.AsSpan(29), Crc32(bomb.AsSpan(12, 17)));
        var ex = Assert.Throws<NotSupportedException>(() => ImagePrep.Prepare(bomb, "image/png", 1280));
        Assert.Contains("too large", ex.Message);
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    internal static async Task<(Guid Id, string Reader)> UploadAsync(ApiFactory api, Guid user, byte[]? bytes = null)
    {
        if (bytes is null)
        {
            using var image = new Mat(60, 40, MatType.CV_8UC3, Scalar.White);
            bytes = image.ToBytes(".jpg");
        }
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        var response = await api.As(user).PostAsync("/api/receipts/scans", new MultipartFormDataContent { { content, "file", "r.jpg" } });
        var body = await response.JsonAsync();
        return (body.Id(), body.GetProperty("reader").GetString()!);
    }

    private static AgentConfig TempConfig() => AgentConfig.Load(Path.Combine(Path.GetTempPath(), $"agent-{Guid.NewGuid():N}.json"));

    internal sealed class FakeHost(IReceiptModel? model = null) : IModelHost
    {
        public IReceiptModel Model { get; } = model ?? new FakeModel();
        public string ModelName => "fake-model";
        public bool IsRunning => true;
        public int Applied { get; private set; }
        public (int? Threads, int? Context) Last { get; private set; }
        public Task ApplyAsync(int? threads, int? contextSize, CancellationToken ct) { Applied++; Last = (threads, contextSize); return Task.CompletedTask; }
        public Task EnsureRunningAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeModel : IReceiptModel
    {
        public Task<ReceiptResult> ReadAsync(byte[] jpeg, CancellationToken ct) =>
            Task.FromResult(new ReceiptResult("Mercator", new DateOnly(2026, 12, 20), 259, "EUR", [new ResultLine("KRUH BELI", 1, 259)]));
        public Task<DateOnly?> ReadDateAsync(byte[] jpeg, CancellationToken ct) => Task.FromResult<DateOnly?>(null);
    }
}
