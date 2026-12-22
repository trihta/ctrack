using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Ctrack.ReceiptAgent;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Ctrack.Tests;

/// <summary>What the agent's processes share through files in the agent folder: status.json and the lock.</summary>
public sealed class AgentDesktopTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ctrack-agent-").FullName;

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.Delete(_dir, true);
    }

    private static AgentStatus Sample(DateTime updatedAt) => new("connected", "idle", 3, 1, 12.5, "Reading took too long",
        updatedAt.AddSeconds(15), "fake-model", 10, 0, 8192, false, "0.3.0", "cli", 4242, updatedAt);

    private AgentConfig Config() => AgentConfig.Load(Path.Combine(_dir, "agent.json"));

    private void MakeReadOnly()
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    [Fact]
    public void Status_file_round_trips_and_writes_atomically()
    {
        Assert.Null(AgentStatusFile.Read(_dir));
        var status = Sample(DateTime.UtcNow);
        AgentStatusFile.Write(_dir, status with { Read = 2 });
        AgentStatusFile.Write(_dir, status); // replaces the previous file
        Assert.Equal(status, AgentStatusFile.Read(_dir));
        Assert.Equal(AgentStatusFile.FileName, Path.GetFileName(Assert.Single(Directory.GetFiles(_dir))));

        File.WriteAllText(Path.Combine(_dir, AgentStatusFile.FileName), "{ half a fi");
        Assert.Null(AgentStatusFile.Read(_dir));
    }

    [Fact]
    public void Status_is_stale_when_old_or_process_gone()
    {
        var now = DateTime.UtcNow;
        Assert.False(AgentStatusFile.IsLive(Sample(now.AddMinutes(-3)), now, _ => true));
        Assert.False(AgentStatusFile.IsLive(Sample(now.AddSeconds(-10)), now, _ => false));
        Assert.True(AgentStatusFile.IsLive(Sample(now.AddSeconds(-10)), now, pid => pid == 4242));
    }

    [Fact]
    public void Status_write_failure_does_not_throw()
    {
        if (OperatingSystem.IsWindows()) return;
        MakeReadOnly();
        AgentStatusFile.Write(_dir, Sample(DateTime.UtcNow));
        Assert.Null(AgentStatusFile.Read(_dir));
    }

    [Fact]
    public void Unwritable_folder_does_not_stop_logging_or_locking()
    {
        if (OperatingSystem.IsWindows()) return;
        MakeReadOnly();
        var console = new StringWriter();
        using var log = new AgentLog(console, Path.Combine(_dir, "logs"));
        log.WriteLine("first");
        log.WriteLine("second");
        Assert.Contains("second", console.ToString());
        using var instance = InstanceLock.TryAcquire(_dir);
        Assert.NotNull(instance); // nobody holds it: a folder that can't be written to is not "already running"
    }

    [Fact]
    public void Only_one_agent_per_folder()
    {
        var first = InstanceLock.TryAcquire(_dir);
        Assert.NotNull(first);
        Assert.Null(InstanceLock.TryAcquire(_dir));
        first.Dispose();
        using var again = InstanceLock.TryAcquire(_dir);
        Assert.NotNull(again);
    }

    [Fact]
    public async Task Cli_run_refuses_a_second_agent_with_exit_code_4()
    {
        var config = Config();
        config.ServerUrl = "http://127.0.0.1:9";
        config.Token = "ctra_test";
        config.Save();
        using var held = InstanceLock.TryAcquire(_dir);

        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { Path.Combine(AppContext.BaseDirectory, "ctrack-agent.dll"), "run", "--config", config.Path })
            psi.ArgumentList.Add(a);
        using var process = Process.Start(psi)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(true); }

        Assert.Equal(4, process.ExitCode);
        Assert.Contains("Another ctrack agent is already running in this folder (see status.json).", await error);
        Assert.DoesNotContain("Starting local model", await output);
    }

    [Fact]
    public async Task Runner_writes_status_while_working()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var ana = await api.UserAsync("ana");
        var code = (await api.As(ana).PostJsonAsync("/api/agents/pairing", new { })).GetProperty("code").GetString()!;
        var (_, token) = await new CtrackClient(api.CreateClient(), null).PairAsync(code, null);
        await CommunityAgentTests.UploadAsync(api, ana);

        var runner = new AgentRunner(new CtrackClient(api.CreateClient(), token), new CommunityAgentTests.FakeHost(), Config(), TextWriter.Null);
        Assert.True(await runner.ProcessOnceAsync(CancellationToken.None));

        var status = AgentStatusFile.Read(_dir)!;
        Assert.Equal("connected", status.Connection);
        Assert.Equal("idle", status.State);
        Assert.Equal(1, status.Read);
        Assert.Equal(0, status.Failed);
        Assert.Equal("cli", status.RunMode);
        Assert.Equal("fake-model", status.Model);
        Assert.Equal(10, status.PollSeconds);
        Assert.Equal(8192, status.ContextSize);
        Assert.Equal(CtrackClient.Version, status.Version);
        Assert.Equal(Environment.ProcessId, status.ProcessId);
        Assert.Null(status.NextRetryAt);
        Assert.True(AgentStatusFile.IsLive(status, DateTime.UtcNow, _ => true));
        // No stores, items or amounts.
        var json = File.ReadAllText(Path.Combine(_dir, AgentStatusFile.FileName));
        Assert.DoesNotContain("Mercator", json);
        Assert.DoesNotContain("KRUH", json);
    }

    [Fact]
    public async Task Runner_records_the_next_retry_and_stays_fresh_while_waiting()
    {
        var runner = new AgentRunner(CtrackClient.For("http://127.0.0.1:9", "ctra_test"), new CommunityAgentTests.FakeHost(), Config(),
            TextWriter.Null, "service") { StatusRefresh = TimeSpan.FromMilliseconds(200) };
        using var cts = new CancellationTokenSource();
        var run = runner.RunAsync(cts.Token);
        try
        {
            var first = await WaitForAsync(s => s.NextRetryAt is not null);
            Assert.Equal("offline", first.Connection);
            Assert.Equal("service", first.RunMode);
            Assert.InRange((first.NextRetryAt!.Value - first.UpdatedAt).TotalSeconds, 10, 20);
            // The first backoff is 15 s: the file is still rewritten meanwhile, so it doesn't look stopped.
            await WaitForAsync(s => s.UpdatedAt > first.UpdatedAt);
        }
        finally
        {
            cts.Cancel();
            await run;
        }
    }

    [Fact]
    public void Leftover_lock_file_that_cannot_be_written_does_not_count_as_running()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_dir, InstanceLock.FileName);
        foreach (var mode in new[] { UnixFileMode.UserRead, UnixFileMode.None })
        {
            File.WriteAllText(path, ""); // left behind by a killed agent
            File.SetUnixFileMode(path, mode);
            using (var instance = InstanceLock.TryAcquire(_dir)) Assert.NotNull(instance);
            if (File.Exists(path)) File.Delete(path);
        }
        File.WriteAllText(path, "");
        File.SetUnixFileMode(path, UnixFileMode.UserRead);
        MakeReadOnly();
        using var inReadOnlyFolder = InstanceLock.TryAcquire(_dir);
        Assert.NotNull(inReadOnlyFolder);
        Assert.Null(InstanceLock.TryAcquire(_dir)); // and it is a real lock
    }

    [Fact]
    public void Held_lock_is_refused_even_when_the_file_cannot_be_written()
    {
        if (OperatingSystem.IsWindows()) return;
        using var held = InstanceLock.TryAcquire(_dir);
        File.SetUnixFileMode(Path.Combine(_dir, InstanceLock.FileName), UnixFileMode.UserRead);
        MakeReadOnly();
        Assert.Null(InstanceLock.TryAcquire(_dir));
    }

    [Fact]
    public async Task Failed_submit_with_the_server_down_reports_idle_and_offline()
    {
        var server = new FakeServer { FailSubmits = int.MaxValue };
        var runner = Runner(server, new HookHost(), TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource();
        var run = runner.RunAsync(cts.Token);
        try
        {
            var status = await WaitForAsync(s => s.Connection == "offline");
            Assert.Equal("idle", status.State);
            Assert.NotNull(status.NextRetryAt);
        }
        finally
        {
            cts.Cancel();
            await run;
        }
    }

    [Fact]
    public async Task After_reconnecting_the_retry_time_is_gone_while_the_next_scan_is_read()
    {
        var server = new FakeServer { FailSubmits = 2, Jobs = 2 }; // the result and the error report of the first scan
        var seen = new List<AgentStatus>();
        var host = new HookHost { OnRead = () => seen.Add(AgentStatusFile.Read(_dir)!) };
        var runner = Runner(server, host, TimeSpan.FromMilliseconds(100));
        using var cts = new CancellationTokenSource();
        var run = runner.RunAsync(cts.Token);
        try { await WaitForAsync(s => s.Read == 1 && s.State == "idle"); }
        finally
        {
            cts.Cancel();
            await run;
        }
        Assert.Equal(2, seen.Count);
        Assert.Equal("reading", seen[1].State);
        Assert.Equal("connected", seen[1].Connection);
        Assert.Null(seen[1].NextRetryAt);
    }

    [Fact]
    public async Task Stopped_runner_does_not_look_live()
    {
        var runner = Runner(new FakeServer { Jobs = 0 }, new HookHost(), TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource();
        var run = runner.RunAsync(cts.Token);
        await WaitForAsync(s => s.Connection == "connected" && s.State == "idle");
        cts.Cancel();
        await run;
        AssertStopped();
    }

    [Fact]
    public async Task Revoked_runner_does_not_look_live()
    {
        var server = new FakeServer();
        var runner = Runner(server, new HookHost { OnRead = () => server.Revoked = true }, TimeSpan.FromSeconds(30));
        await Assert.ThrowsAsync<AgentUnauthorizedException>(() => runner.RunAsync(CancellationToken.None));
        AssertStopped();

        // Also when the token is refused by the first heartbeat, before the loop (app and CLI start).
        AgentStatusFile.Write(_dir, Sample(DateTime.UtcNow));
        await Assert.ThrowsAsync<AgentUnauthorizedException>(() => runner.HeartbeatAsync(CancellationToken.None, force: true));
        AssertStopped();
    }

    private void AssertStopped()
    {
        var status = AgentStatusFile.Read(_dir)!;
        Assert.Equal("stopped", status.State);
        Assert.Null(status.NextRetryAt);
        Assert.False(AgentStatusFile.IsLive(status, DateTime.UtcNow, _ => true));
    }

    private AgentRunner Runner(FakeServer server, IModelHost host, TimeSpan retry) =>
        new(new CtrackClient(new HttpClient(server) { BaseAddress = new Uri("http://localhost/") }, "ctra_test"), host, Config(),
            TextWriter.Null) { RetryDelay = retry };

    /// <summary>The /agent API, in memory, with failures on demand.</summary>
    private sealed class FakeServer : HttpMessageHandler
    {
        /// <summary>Scans left to hand out.</summary>
        public int Jobs { get; set; } = 1;
        /// <summary>How many result or error posts fail as if the server were down.</summary>
        public int FailSubmits { get; set; }
        public bool Revoked { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (Revoked) return Answer(HttpStatusCode.Unauthorized);
            if (path == "/agent/heartbeat") return Answer(HttpStatusCode.OK, new { settingsVersion = 1, settings = new { } });
            if (path == "/agent/jobs/next")
            {
                if (Jobs == 0) return Answer(HttpStatusCode.NoContent);
                Jobs--;
                using var image = new Image<Rgb24>(40, 60);
                using var jpeg = new MemoryStream();
                image.SaveAsJpeg(jpeg);
                return Answer(HttpStatusCode.OK, new AgentJob(Guid.NewGuid(), "image/jpeg", Convert.ToBase64String(jpeg.ToArray())));
            }
            if (FailSubmits > 0)
            {
                FailSubmits--;
                throw new HttpRequestException("Connection refused");
            }
            return Answer(HttpStatusCode.NoContent);
        }

        private static Task<HttpResponseMessage> Answer(HttpStatusCode code, object? body = null) =>
            Task.FromResult(new HttpResponseMessage(code) { Content = body is null ? null : JsonContent.Create(body) });
    }

    private sealed class HookHost : IModelHost, IReceiptModel
    {
        public Action? OnRead { get; init; }
        public IReceiptModel Model => this;
        public string ModelName => "fake-model";
        public Task ApplyAsync(int? threads, int? contextSize, CancellationToken ct) => Task.CompletedTask;
        public Task EnsureRunningAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<ReceiptResult> ReadAsync(byte[] jpeg, CancellationToken ct)
        {
            OnRead?.Invoke();
            return Task.FromResult(new ReceiptResult(null, null, 100, "EUR", []));
        }
    }

    private async Task<AgentStatus> WaitForAsync(Func<AgentStatus, bool> ready)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (AgentStatusFile.Read(_dir) is { } status && ready(status)) return status;
            await Task.Delay(50);
        }
        throw new TimeoutException("status.json did not reach the expected state");
    }
}
