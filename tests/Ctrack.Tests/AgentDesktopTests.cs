using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Ctrack.ReceiptAgent;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Ctrack.Tests;

/// <summary>What the agent's processes share through files in the agent folder, and the background service.</summary>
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

    private const string WindowsDir = @"C:\Users\Ana\My Files\ctrack agent";
    private const string Account = @"NT SERVICE\ctrack-agent";

    private static string ValueAfter(ServiceCommand command, string key) =>
        command.Arguments[command.Arguments.ToList().IndexOf(key) + 1];

    [Fact]
    public void Windows_service_uses_a_virtual_account_and_quotes_paths()
    {
        var commands = new WindowsServiceManager().InstallCommands(WindowsDir + @"\ctrack-agent.exe", WindowsDir);

        var create = Assert.Single(commands, c => c.Arguments.Contains("create"));
        Assert.Equal("sc.exe", create.FileName);
        Assert.Equal(Account, ValueAfter(create, "obj="));
        Assert.Equal($"\"{WindowsDir}\\ctrack-agent.exe\" run --service", ValueAfter(create, "binPath="));
        Assert.Equal("auto", ValueAfter(create, "start="));
        Assert.Equal("ctrack receipt agent", ValueAfter(create, "DisplayName="));
        var failure = Assert.Single(commands, c => c.Arguments.Contains("failure"));
        Assert.Equal("86400", ValueAfter(failure, "reset="));
        Assert.Equal("restart/60000/restart/60000/restart/300000", ValueAfter(failure, "actions="));
        Assert.DoesNotContain(commands, c => c.Arguments.Any(a => a.Contains("LocalSystem", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void Windows_service_may_only_write_logs_and_the_files_the_agent_keeps()
    {
        var commands = new WindowsServiceManager().InstallCommands(WindowsDir + @"\ctrack-agent.exe", WindowsDir);
        var grants = commands.Where(c => c.FileName == "icacls").ToList();
        Assert.Equal(
            [
                (WindowsDir, $"{Account}:(OI)(CI)RX"),
                (WindowsDir + @"\logs", $"{Account}:(OI)(CI)M"),
                (WindowsDir + @"\agent.json", $"{Account}:M"),
                (WindowsDir + @"\status.json", $"{Account}:M"),
                (WindowsDir + @"\agent.lock", $"{Account}:M"),
            ],
            grants.Select(c => (c.Arguments[0], ValueAfter(c, "/grant"))));
        // What is granted must exist first, and a file that is there already is left as it is (no contents).
        Assert.Equal([null, WindowsDir + @"\logs\.keep", null, WindowsDir + @"\status.json", WindowsDir + @"\agent.lock"],
            grants.Select(c => c.WriteFile));
        Assert.All(grants, c => Assert.Null(c.FileContents));
    }

    private static string Unit(string user, string dir) =>
        Assert.Single(new SystemdServiceManager(user).InstallCommands(dir + "/ctrack-agent", dir), c => c.WriteFile is not null).FileContents!;

    [Fact]
    public void Systemd_unit_runs_as_the_user_and_can_only_write_its_folder()
    {
        var commands = new SystemdServiceManager("ana").InstallCommands("/opt/ctrack agent/ctrack-agent", "/opt/ctrack agent");
        Assert.Equal("/etc/systemd/system/ctrack-agent.service", commands[0].WriteFile);
        Assert.Equal([["daemon-reload"], ["enable", "--now", "ctrack-agent"]], commands.Select(c => c.Arguments.ToArray()));
        Assert.All(commands, c => Assert.Equal("systemctl", c.FileName));
        var lines = commands[0].FileContents!.Split('\n');
        Assert.Contains("User=ana", lines);
        Assert.Contains("ProtectSystem=strict", lines);
        Assert.Contains("NoNewPrivileges=true", lines);
        Assert.Contains("Restart=always", lines);
        Assert.Contains("RestartSec=60", lines);
        Assert.Contains("ExecStart=\"/opt/ctrack agent/ctrack-agent\" run --service", lines);
        // Quoted: systemd splits this setting at spaces.
        Assert.Contains("ReadWritePaths=\"/opt/ctrack agent\"", lines);
        Assert.Contains("Environment=\"DOTNET_BUNDLE_EXTRACT_BASE_DIR=/opt/ctrack agent/.net\"", lines);
    }

    [Fact]
    public void Systemd_unit_escapes_what_systemd_would_expand()
    {
        var lines = Unit("ana", "/opt/100% \"mine\"").Split('\n');
        Assert.Contains("ExecStart=\"/opt/100%% \\\"mine\\\"/ctrack-agent\" run --service", lines);
        Assert.Contains("ReadWritePaths=\"/opt/100%% \\\"mine\\\"\"", lines);
        Assert.Throws<InvalidOperationException>(() => Unit("ana", "/opt/a\nUser=root"));
    }

    [Fact]
    public void Systemd_itself_accepts_the_unit()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/systemd-analyze")) return;
        var dir = Directory.CreateDirectory(Path.Combine(_dir, "my 100% agent")).FullName;
        var exe = Path.Combine(dir, "ctrack-agent");
        File.WriteAllText(exe, "#!/bin/sh\n");
        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var path = Path.Combine(_dir, "ctrack-agent.service");
        var unit = Unit(Environment.UserName, dir);

        string Complaints(string contents)
        {
            File.WriteAllText(path, contents);
            var result = ServiceManager.Run(new ServiceCommand("/usr/bin/systemd-analyze", ["verify", path]));
            return string.Join('\n', result.Output.Split('\n').Where(l => l.Contains("ctrack-agent")));
        }

        Assert.Equal("", Complaints(unit));
        // The check does notice a path split at its space.
        Assert.Contains("ReadWritePaths", Complaints(unit.Replace($"ReadWritePaths=\"{dir.Replace("%", "%%")}\"",
            $"ReadWritePaths={dir.Replace("%", "%%")}")));
    }

    [Fact]
    public void Service_commands_start_stop_and_remove()
    {
        var windows = new WindowsServiceManager();
        Assert.True(windows.NeedsElevation);
        Assert.Equal(["start", "ctrack-agent"], windows.Start().Arguments);
        Assert.Equal(["stop", "ctrack-agent"], windows.Stop().Arguments);
        Assert.Equal([["stop", "ctrack-agent"], ["delete", "ctrack-agent"]], windows.UninstallCommands().Select(c => c.Arguments.ToArray()));

        var linux = new SystemdServiceManager("ana");
        Assert.True(linux.NeedsElevation);
        Assert.Equal(["start", "ctrack-agent"], linux.Start().Arguments);
        Assert.Equal(["stop", "ctrack-agent"], linux.Stop().Arguments);
        Assert.Equal(
            [
                ["systemctl", "disable", "--now", "ctrack-agent"],
                ["rm", "-f", "/etc/systemd/system/ctrack-agent.service"],
                ["systemctl", "daemon-reload"],
            ],
            linux.UninstallCommands().Select(c => c.Arguments.Prepend(c.FileName).ToArray()));
    }

    [Theory]
    [InlineData(1060, "", ServiceState.NotInstalled)]
    [InlineData(0, "        STATE              : 4  RUNNING\r\n", ServiceState.Running)]
    [InlineData(0, "        STATE              : 1  STOPPED\r\n", ServiceState.Stopped)]
    [InlineData(0, "        STATE              : 3  STOP_PENDING\r\n", ServiceState.Unknown)]
    [InlineData(5, "Access is denied.", ServiceState.Unknown)]
    public void Windows_service_state_comes_from_sc_query(int exitCode, string output, ServiceState expected) =>
        Assert.Equal(expected, new WindowsServiceManager(_ => new ServiceResult(exitCode, output)).Query());

    [Theory]
    [InlineData("active\n", ServiceState.Running)]
    [InlineData("inactive\n", ServiceState.Stopped)]
    [InlineData("failed\n", ServiceState.Stopped)]
    [InlineData("activating\n", ServiceState.Unknown)]
    public void Systemd_service_state_comes_from_is_active(string output, ServiceState expected)
    {
        var unit = Path.Combine(_dir, "ctrack-agent.service");
        var manager = new SystemdServiceManager("ana", _ => new ServiceResult(0, output), unit);
        Assert.Equal(ServiceState.NotInstalled, manager.Query());
        File.WriteAllText(unit, "");
        Assert.Equal(expected, manager.Query());
    }

    [Fact]
    public void Running_a_service_command_writes_its_file_first()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_dir, "sub", "file");
        Assert.Equal(0, ServiceManager.Run(new ServiceCommand("true", [], path)).ExitCode);
        Assert.Equal("", File.ReadAllText(path));
        File.WriteAllText(path, "keep");
        ServiceManager.Run(new ServiceCommand("true", [], path)); // only makes sure it exists
        Assert.Equal("keep", File.ReadAllText(path));
        ServiceManager.Run(new ServiceCommand("true", [], path, "new"));
        Assert.Equal("new", File.ReadAllText(path));
        Assert.NotEqual(0, ServiceManager.Run(new ServiceCommand("/no/such/program", [])).ExitCode);
    }

    /// <summary>The Windows service may write status.json but not create files next to it.</summary>
    [Fact]
    public void Status_is_written_in_place_when_the_folder_allows_no_new_files()
    {
        if (OperatingSystem.IsWindows()) return;
        AgentStatusFile.Write(_dir, Sample(DateTime.UtcNow) with { Read = 1 });
        MakeReadOnly();
        AgentStatusFile.Write(_dir, Sample(DateTime.UtcNow) with { Read = 7 });
        Assert.Equal(7, AgentStatusFile.Read(_dir)!.Read);
    }

    /// <summary>A deleted and re-made file would lose the permission the Windows service was given on it.</summary>
    [Fact]
    public void Lock_file_stays_after_the_agent_stops()
    {
        InstanceLock.TryAcquire(_dir)!.Dispose();
        Assert.True(File.Exists(Path.Combine(_dir, InstanceLock.FileName)));
        using var again = InstanceLock.TryAcquire(_dir);
        Assert.NotNull(again);
    }

    private Process Agent(params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "ctrack-agent.dll"));
        foreach (var a in args) psi.ArgumentList.Add(a);
        return Process.Start(psi)!;
    }

    private static async Task<(int ExitCode, string Output, string Error)> FinishAsync(Process process)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(true); }
        return (process.ExitCode, await output, await error);
    }

    /// <summary>systemd stops a service with SIGTERM.</summary>
    [Fact]
    public async Task Service_run_stops_cleanly_on_sigterm()
    {
        if (OperatingSystem.IsWindows()) return;
        var config = Config();
        config.ServerUrl = "http://127.0.0.1:9";
        config.Token = "ctra_test";
        config.Llama.ExternalUrl = "http://127.0.0.1:9";
        config.Save();

        using var process = Agent("run", "--service", "--config", config.Path);
        var finished = FinishAsync(process);
        try
        {
            var running = await WaitForAsync(s => s.NextRetryAt is not null, 30);
            Assert.Equal("service", running.RunMode);
            Assert.Equal(0, ServiceManager.Run(new ServiceCommand("kill", ["-TERM", process.Id.ToString()])).ExitCode);
            var (exitCode, _, _) = await finished;
            Assert.Equal(0, exitCode);
            AssertStopped();
        }
        finally { if (!process.HasExited) process.Kill(true); }
    }

    [Fact]
    public async Task Cli_service_commands_need_administrator_rights()
    {
        // Never as root: that would really install the service.
        if (!OperatingSystem.IsLinux() || Environment.IsPrivilegedProcess) return;
        foreach (var action in new[] { "install", "uninstall", "start", "stop" })
        {
            using var process = Agent("service", action);
            var (exitCode, _, error) = await FinishAsync(process);
            Assert.Equal(5, exitCode);
            Assert.Contains("Run this with sudo.", error);
        }
        using var unknown = Agent("service", "restart");
        Assert.Equal(2, (await FinishAsync(unknown)).ExitCode);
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

    private async Task<AgentStatus> WaitForAsync(Func<AgentStatus, bool> ready, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (AgentStatusFile.Read(_dir) is { } status && ready(status)) return status;
            await Task.Delay(50);
        }
        throw new TimeoutException("status.json did not reach the expected state");
    }
}
