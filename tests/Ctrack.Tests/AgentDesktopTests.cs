using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Ctrack.ReceiptAgent;
using OpenCvSharp;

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

    private const string System32 = @"C:\Windows\System32";
    private static WindowsServiceManager Windows() => new(systemDirectory: System32);
    private static readonly string[] Systemctls = ["/usr/bin/systemctl", "/bin/systemctl"];

    [Fact]
    public void Windows_service_uses_a_virtual_account_and_quotes_paths()
    {
        var commands = Windows().InstallCommands(WindowsDir + @"\ctrack-agent.exe", WindowsDir);

        var create = Assert.Single(commands, c => c.Arguments.Contains("create"));
        Assert.Equal(System32 + @"\sc.exe", create.FileName);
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
        var commands = Windows().InstallCommands(WindowsDir + @"\ctrack-agent.exe", WindowsDir);
        var grants = commands.Where(c => c.FileName == System32 + @"\icacls.exe").ToList();
        Assert.Equal(
            [
                (WindowsDir, $"{Account}:(OI)(CI)RX"),
                (WindowsDir + @"\logs", $"{Account}:(OI)(CI)M"),
                (WindowsDir + @"\status.json", $"{Account}:M"),
                (WindowsDir + @"\agent.lock", $"{Account}:M"),
            ],
            grants.Select(c => (c.Arguments[0], ValueAfter(c, "/grant"))));
        // What is granted must exist first, and a file that is there already is left as it is (no contents).
        Assert.Equal([null, WindowsDir + @"\logs\.keep", WindowsDir + @"\status.json", WindowsDir + @"\agent.lock"],
            grants.Select(c => c.WriteFile));
        Assert.All(grants, c => Assert.Null(c.FileContents));
        // agent.json names the llama-server program: the service only reads it.
        Assert.DoesNotContain(commands, c => c.Arguments.Any(a => a.Contains("agent.json")));
    }

    private static string Unit(string user, string dir) =>
        Assert.Single(new SystemdServiceManager(user).InstallCommands(dir + "/ctrack-agent", dir), c => c.WriteFile is not null).FileContents!;

    [Fact]
    public void Systemd_unit_runs_as_the_user_and_can_only_write_its_folder()
    {
        var commands = new SystemdServiceManager("ana").InstallCommands("/opt/ctrack agent/ctrack-agent", "/opt/ctrack agent");
        Assert.Equal("/etc/systemd/system/ctrack-agent.service", commands[0].WriteFile);
        Assert.Equal([["daemon-reload"], ["enable", "--now", "ctrack-agent"]], commands.Select(c => c.Arguments.ToArray()));
        Assert.All(commands, c => Assert.Contains(c.FileName, Systemctls));
        var lines = commands[0].FileContents!.Split('\n');
        Assert.Contains("User=ana", lines);
        Assert.Contains("ProtectSystem=strict", lines);
        Assert.Contains("ProtectHome=read-only", lines); // strict leaves /home writable
        Assert.Contains("NoNewPrivileges=true", lines);
        Assert.Contains("Restart=always", lines);
        Assert.Contains("RestartSec=60", lines);
        // Not paired (2) or token refused (3): starting again can't help.
        Assert.Contains("RestartPreventExitStatus=2 3", lines);
        Assert.Contains("ExecStart=\"/opt/ctrack agent/ctrack-agent\" run --service", lines);
        // Quoted: systemd splits this setting at spaces.
        Assert.Contains("ReadWritePaths=\"/opt/ctrack agent\"", lines);
        Assert.Contains("Environment=\"DOTNET_BUNDLE_EXTRACT_BASE_DIR=/opt/ctrack agent/.net\"", lines);
    }

    /// <summary>The service decodes untrusted photos: it must not be able to change what is later run with sudo.</summary>
    [Fact]
    public void Systemd_unit_keeps_the_programs_the_model_and_the_settings_read_only()
    {
        // "-": a missing one doesn't stop the service from starting.
        Assert.Contains("ReadOnlyPaths=\"-/opt/ctrack agent/ctrack-agent\" \"-/opt/ctrack agent/agent.json\" "
            + "\"-/opt/ctrack agent/ctrack-agent-gui\" \"-/opt/ctrack agent/llama\" \"-/opt/ctrack agent/model\"", Unit("ana", "/opt/ctrack agent").Split('\n'));
        Assert.Contains("\"-/opt/100%% \\\"mine\\\"/llama\"", Unit("ana", "/opt/100% \"mine\""));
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
        var unit = Unit(Environment.UserName == "root" ? "nobody" : Environment.UserName, dir);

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
        Assert.Contains("ReadOnlyPaths", Complaints(unit.Replace("ReadOnlyPaths=\"-", "ReadOnlyPaths=\"-not/absolute")));
    }

    [Fact]
    public void Service_commands_start_stop_and_remove()
    {
        var windows = Windows();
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
            linux.UninstallCommands().Select(c => c.Arguments.Prepend(Path.GetFileName(c.FileName)).ToArray()));
    }

    /// <summary>A bare name would be looked up in the program's folder and the current one first, under sudo or as administrator.</summary>
    [Fact]
    public void Service_programs_are_named_by_their_full_path()
    {
        static IEnumerable<string> Programs(IServiceManager manager, string dir) =>
            manager.InstallCommands(dir + "/ctrack-agent", dir).Concat(manager.UninstallCommands())
                .Append(manager.Start()).Append(manager.Stop()).Select(c => c.FileName);

        Assert.All(Programs(new SystemdServiceManager("ana"), "/opt/ctrack"),
            p => Assert.Matches("^(/usr)?/bin/(systemctl|rm)$", p));
        Assert.All(Programs(Windows(), WindowsDir), p => Assert.Matches(@"^C:\\Windows\\System32\\(sc|icacls)\.exe$", p));

        var asked = new List<string>();
        ServiceResult Note(ServiceCommand c) { asked.Add(c.FileName); return new ServiceResult(0, ""); }
        new WindowsServiceManager(Note, System32).Query();
        var unit = Path.Combine(_dir, "ctrack-agent.service");
        File.WriteAllText(unit, "");
        new SystemdServiceManager("ana", Note, unit).Query();
        Assert.Equal(System32 + @"\sc.exe", asked[0]);
        Assert.Contains(asked[1], Systemctls);
    }

    [Theory]
    [InlineData("ana", null, "root", "ana")]
    [InlineData(null, "bor", "root", "bor")]
    [InlineData("", "bor", "root", "bor")]
    [InlineData(null, null, "cene", "cene")]
    [InlineData(null, null, "root", "root")]
    public void Service_user_is_whoever_used_sudo_or_doas(string? sudoUser, string? doasUser, string current, string expected) =>
        Assert.Equal(expected, ServiceManager.InstallingUser(
            name => name == "SUDO_USER" ? sudoUser : name == "DOAS_USER" ? doasUser : null, current));

    [Theory]
    [InlineData("root")]
    [InlineData("")]
    public void Systemd_service_is_never_installed_as_root(string user)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Unit(user, "/opt/ctrack"));
        Assert.Contains("sudo from the account", error.Message);
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData("d:")]
    public void Windows_service_is_not_installed_in_a_drive_root(string dir)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Windows().InstallCommands(dir + "ctrack-agent.exe", dir));
        Assert.Contains("folder of its own", error.Message);
    }

    [Fact]
    public void Failed_install_says_to_uninstall_before_trying_again()
    {
        var commands = Windows().InstallCommands(WindowsDir + @"\ctrack-agent.exe", WindowsDir);
        var ran = 0;
        var error = ServiceManager.RunInstall(commands, _ => ++ran < 4 ? new ServiceResult(0, "") : new ServiceResult(1332, "No mapping."));
        Assert.Equal(4, ran); // stops at the failure
        Assert.Contains("No mapping.", error);
        Assert.Contains("ctrack-agent service uninstall", error);
        Assert.Null(ServiceManager.RunInstall(commands, _ => new ServiceResult(0, "")));
    }

    [Fact]
    public void Service_hints_say_which_rights_the_command_needs()
    {
        Assert.Equal("`sudo ./ctrack-agent service start`", ServiceManager.Hint("start", windows: false));
        Assert.Equal(@"`.\ctrack-agent service start` in an administrator terminal", ServiceManager.Hint("start", windows: true));
        var error = ServiceManager.RunInstall(new SystemdServiceManager("ana").InstallCommands("/opt/c/ctrack-agent", "/opt/c"),
            _ => new ServiceResult(1, "No."));
        Assert.Contains(ServiceManager.Hint("uninstall"), error);
    }

    [Fact]
    public void Stopping_a_stopped_windows_service_is_not_a_failure()
    {
        var removal = Windows().UninstallCommands();
        Assert.Null(ServiceManager.RunAll(removal, c => new ServiceResult(c.Arguments[0] == "stop" ? 1062 : 0, "")));
        Assert.Contains("Access is denied.", ServiceManager.RunAll(removal, _ => new ServiceResult(5, "Access is denied.")));
    }

    [Fact]
    public void Service_command_whose_file_cannot_be_written_is_a_failure_not_a_crash()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_dir, "file");
        File.WriteAllText(path, "");
        var result = ServiceManager.Run(new ServiceCommand("true", [], Path.Combine(path, "below a file")));
        Assert.NotEqual(0, result.ExitCode);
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

    /// <summary>Reading takes minutes: a finished result waits for the server, and nothing else is read before it is sent.</summary>
    [Theory]
    [InlineData(null)] // connection refused
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    public async Task Finished_result_is_sent_again_until_the_server_takes_it(HttpStatusCode? answer)
    {
        var server = new FakeServer { FailSubmits = 3, SubmitAnswer = answer, Jobs = 2 };
        var takenBefore = new List<int>();
        var host = new HookHost { OnRead = () => takenBefore.Add(server.Results.Count) };
        var log = new StringWriter();
        await WhileRunningAsync(Runner(server, host, TimeSpan.FromMilliseconds(50), log: log), async () =>
        {
            var after = await WaitForAsync(s => s.Read == 2 && s.State == "idle");
            Assert.Equal((0, "connected", (string?)null), (after.Failed, after.Connection, after.LastError));
        });
        Assert.Equal([0, 4], takenBefore); // 3 failures and a success before the second receipt is read
        Assert.Empty(server.Errors);
        Assert.Single(server.Results.Take(4).Distinct()); // the same result each time
        Assert.Contains("could not be sent", log.ToString());
        AssertNoContent(log.ToString());
    }

    [Fact]
    public async Task Result_that_waits_for_the_server_shows_and_the_pauses_grow()
    {
        var server = new FakeServer { FailSubmits = int.MaxValue };
        var log = new StringWriter();
        await WhileRunningAsync(Runner(server, new HookHost(), TimeSpan.FromSeconds(1), log: log), async () =>
        {
            var waiting = await WaitForAsync(s => s.Connection == "offline" && s.NextRetryAt is not null);
            Assert.Equal(("reading", 0, 0), (waiting.State, waiting.Read, waiting.Failed));
            await WaitUntilAsync(() => server.Results.Count == 3);
            AssertNoContent(File.ReadAllText(Path.Combine(_dir, AgentStatusFile.FileName)));
        });
        var times = server.ResultTimes.ToArray();
        // Never earlier than said; how much later is up to the computer.
        Assert.True((times[1] - times[0]).TotalSeconds > 0.9);
        Assert.True((times[2] - times[1]).TotalSeconds > 1.9);
        // Stopped while waiting: said in the log, and nothing of the result is left on the disk.
        Assert.Contains("stopped before the result", log.ToString());
        AssertNoContent(log.ToString());
        AssertStopped();
        Assert.All(Directory.GetFiles(_dir, "*", SearchOption.AllDirectories), f => Assert.DoesNotContain("KRUH", File.ReadAllText(f)));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task Refused_result_is_not_sent_again(HttpStatusCode answer)
    {
        var server = new FakeServer { FailSubmits = 1, SubmitAnswer = answer, Jobs = 2 };
        var log = new StringWriter();
        await WhileRunningAsync(Runner(server, new HookHost(), TimeSpan.FromSeconds(30), log: log), async () =>
        {
            var after = await WaitForAsync(s => s.Read == 1 && s.State == "idle"); // the second one
            Assert.Equal((0, "connected"), (after.Failed, after.Connection));
        });
        Assert.Equal(2, server.Results.Count);
        Assert.Empty(server.Errors);
        Assert.Contains($"the server does not take the result ({(int)answer})", log.ToString());
        AssertNoContent(log.ToString());
    }

    [Fact]
    public async Task Token_refused_with_the_result_stops_the_agent()
    {
        var server = new FakeServer { FailSubmits = 1, SubmitAnswer = HttpStatusCode.Unauthorized };
        var log = new StringWriter();
        await Assert.ThrowsAsync<AgentUnauthorizedException>(() => Runner(server, new HookHost(), TimeSpan.FromSeconds(30), log: log).RunAsync(CancellationToken.None));
        Assert.Single(server.Results);
        Assert.Empty(server.Errors);
        Assert.Contains("the server does not take the result (401)", log.ToString());
        AssertNoContent(log.ToString());
        AssertStopped();
    }

    /// <summary>The server can't use it, now or later: the person who sent the receipt is told.</summary>
    [Fact]
    public async Task Result_the_server_calls_wrong_is_reported_as_failed()
    {
        var server = new FakeServer { FailSubmits = 1, SubmitAnswer = HttpStatusCode.BadRequest };
        await WhileRunningAsync(Runner(server, new HookHost(), TimeSpan.FromSeconds(30)), async () =>
        {
            var after = await WaitForAsync(s => s.Failed == 1 && s.State == "idle");
            Assert.Equal((0, AgentRunner.ResultNotAccepted), (after.Read, after.LastError));
        });
        Assert.Single(server.Results);
        Assert.Contains(AgentRunner.ResultNotAccepted, Assert.Single(server.Errors));
    }

    [Fact]
    public async Task Result_is_given_up_after_the_time_allowed()
    {
        // Asks every 2 seconds, not 10: the second scan may be there only after the agent has asked once more.
        var server = new FakeServer { FailSubmits = int.MaxValue, Settings = (1, new { pollSeconds = 2 }) };
        var log = new StringWriter();
        var runner = new AgentRunner(Client(server), new HookHost(), Config(), log)
            { RetryDelay = TimeSpan.FromMilliseconds(100), ResultPatience = TimeSpan.FromSeconds(1) };
        await WhileRunningAsync(runner, async () =>
        {
            await WaitUntilAsync(() => server.Results.Count >= 3);
            var after = await WaitForAsync(s => s.State == "idle"); // "reading" until then
            var sent = server.Results.Count;
            Assert.InRange(sent, 3, 5); // after 0, 100, 300 and 700 ms, and once more when the second is up
            Assert.Equal((0, 0), (after.Read, after.Failed)); // not reported as failed: the server hands it out again
            server.FailSubmits = 0;
            server.Jobs = 1;
            await WaitForAsync(s => s.Read == 1);
            Assert.Equal(sent + 1, server.Results.Count);
        });
        Assert.Contains("given up", log.ToString());
        Assert.Empty(server.Errors);
        AssertNoContent(log.ToString());
    }

    [Fact]
    public async Task Result_is_sent_again_after_a_try_that_took_too_long()
    {
        var server = new FakeServer { FailSubmits = 1, SubmitsTimeOut = true };
        await WhileRunningAsync(Runner(server, new HookHost(), TimeSpan.FromMilliseconds(50)), async () =>
            Assert.Equal(0, (await WaitForAsync(s => s.Read == 1 && s.State == "idle")).Failed));
        Assert.Equal(2, server.Results.Count);
        Assert.Empty(server.Errors);
    }

    /// <summary>The server itself fails on this result each time: handed out again, the scan would be read for ever.</summary>
    [Fact]
    public async Task Result_that_still_breaks_the_server_when_the_time_is_up_is_reported_as_failed()
    {
        var server = new FakeServer { FailSubmits = int.MaxValue, SubmitAnswer = HttpStatusCode.InternalServerError, OnlyResultsFail = true };
        var log = new StringWriter();
        var runner = new AgentRunner(Client(server), new HookHost(), Config(), log)
            { RetryDelay = TimeSpan.FromMilliseconds(100), ResultPatience = TimeSpan.FromSeconds(1) };
        await WhileRunningAsync(runner, async () => await WaitForAsync(s => s.Failed == 1 && s.State == "idle"));
        Assert.Contains(AgentRunner.ResultNotAccepted, Assert.Single(server.Errors));
        AssertNoContent(log.ToString());
    }

    /// <summary>A server that only turns results away still hears from the agent and doesn't call it offline.</summary>
    [Fact]
    public async Task Server_hears_from_the_agent_while_a_result_waits()
    {
        var server = new FakeServer { FailSubmits = int.MaxValue, SubmitAnswer = HttpStatusCode.TooManyRequests };
        await WhileRunningAsync(Runner(server, new HookHost(), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100)), async () =>
        {
            await WaitUntilAsync(() => server.Results.Count == 1);
            var seen = server.Heartbeats.Count;
            await WaitUntilAsync(() => server.Heartbeats.Count >= seen + 3);
            Assert.Equal("connected", AgentStatusFile.Read(_dir)!.Connection);
        });
    }

    private static void AssertNoContent(string text)
    {
        foreach (var secret in new[] { "LIPA", "KRUH", "16,62", "1662" }) Assert.DoesNotContain(secret, text);
    }

    [Fact]
    public async Task After_reconnecting_the_retry_time_is_gone_while_the_next_scan_is_read()
    {
        var server = new FakeServer { FailSubmits = 2, Jobs = 2 }; // the result of the first scan, twice
        var seen = new List<AgentStatus>();
        var host = new HookHost { OnRead = () => seen.Add(AgentStatusFile.Read(_dir)!) };
        var runner = Runner(server, host, TimeSpan.FromMilliseconds(100));
        using var cts = new CancellationTokenSource();
        var run = runner.RunAsync(cts.Token);
        try { await WaitForAsync(s => s.Read == 2 && s.State == "idle"); }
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
        Assert.Equal(AgentRunner.TokenRefused, AgentStatusFile.Read(_dir)!.LastError);

        // Also when the token is refused by the first heartbeat, before the loop (app and CLI start).
        AgentStatusFile.Write(_dir, Sample(DateTime.UtcNow));
        await Assert.ThrowsAsync<AgentUnauthorizedException>(() => runner.HeartbeatAsync(CancellationToken.None, force: true));
        AssertStopped();
        Assert.Equal(AgentRunner.TokenRefused, AgentStatusFile.Read(_dir)!.LastError);
    }

    /// <summary>A long receipt takes many minutes; the server calls an agent offline after 3 without a heartbeat.</summary>
    [Fact]
    public async Task Server_and_status_file_hear_from_the_agent_while_a_receipt_is_read()
    {
        var server = new FakeServer();
        var finish = new TaskCompletionSource();
        var host = new HookHost { Reading = () => finish.Task };
        var runner = Runner(server, host, TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100));
        using var cts = new CancellationTokenSource();
        var run = runner.RunAsync(cts.Token);
        try
        {
            var first = await WaitForAsync(s => s.State == "reading");
            await WaitUntilAsync(() => server.Heartbeats.Count(h => h.Contains("\"state\":\"reading\"")) >= 3);
            var later = await WaitForAsync(s => s.UpdatedAt > first.UpdatedAt);
            Assert.Equal("reading", later.State);
            Assert.Equal("connected", later.Connection);
            finish.SetResult();
            await WaitForAsync(s => s.Read == 1 && s.State == "idle");
        }
        finally
        {
            finish.TrySetResult();
            cts.Cancel();
            await run;
        }
    }

    [Fact]
    public async Task Settings_that_arrive_during_a_read_are_applied_after_it()
    {
        var server = new FakeServer();
        var finish = new TaskCompletionSource();
        var host = new HookHost { Reading = () => finish.Task };
        var runner = Runner(server, host, TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100));
        using var cts = new CancellationTokenSource();
        var run = runner.RunAsync(cts.Token);
        try
        {
            await WaitForAsync(s => s.State == "reading");
            server.Settings = (2, new { threads = 3, pollSeconds = 77, paused = true });
            var seen = server.Heartbeats.Count;
            await WaitUntilAsync(() => server.Heartbeats.Count >= seen + 2);
            Assert.DoesNotContain(3, host.Applied);
            Assert.Equal(10, AgentStatusFile.Read(_dir)!.PollSeconds);
            finish.SetResult();
            var after = await WaitForAsync(s => s.State == "paused");
            Assert.Equal(1, after.Read);
            Assert.Equal(77, after.PollSeconds);
            Assert.Contains(3, host.Applied);
        }
        finally
        {
            finish.TrySetResult();
            cts.Cancel();
            await run;
        }
    }

    [Fact]
    public async Task Server_that_goes_away_during_a_read_shows_and_does_not_end_the_read()
    {
        var server = new FakeServer();
        var finish = new TaskCompletionSource();
        var runner = Runner(server, new HookHost { Reading = () => finish.Task }, TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100));
        using var cts = new CancellationTokenSource();
        var run = runner.RunAsync(cts.Token);
        try
        {
            await WaitForAsync(s => s.State == "reading");
            server.FailHeartbeats = true;
            var offline = await WaitForAsync(s => s.Connection == "offline");
            Assert.Equal("reading", offline.State);
            Assert.NotNull(offline.NextRetryAt);
            server.FailHeartbeats = false;
            var back = await WaitForAsync(s => s.Connection == "connected");
            Assert.Equal("reading", back.State);
            Assert.Null(back.NextRetryAt);
            finish.SetResult();
            Assert.Equal(0, (await WaitForAsync(s => s.Read == 1)).Failed);
        }
        finally
        {
            finish.TrySetResult();
            cts.Cancel();
            await run;
        }
    }

    /// <summary>Otherwise the last status would look live until it is 2 minutes old.</summary>
    [Fact]
    public async Task Model_that_cannot_start_leaves_a_stopped_status_with_the_reason()
    {
        foreach (var reachable in new[] { true, false })
        {
            AgentStatusFile.Write(_dir, Sample(DateTime.UtcNow));
            var server = new FakeServer { FailHeartbeats = !reachable };
            var host = new HookHost { OnApply = () => throw new FileNotFoundException("The model was not found at /home/ana/x.") };
            await Assert.ThrowsAsync<FileNotFoundException>(() =>
                Runner(server, host, TimeSpan.FromSeconds(30)).StartAndRunAsync(CancellationToken.None));
            AssertStopped();
            Assert.Equal("The local model could not be started", AgentStatusFile.Read(_dir)!.LastError);
        }
    }

    [Fact]
    public async Task Agent_starts_without_the_server_and_connects_later()
    {
        var server = new FakeServer { FailHeartbeats = true, Jobs = 0 };
        var host = new HookHost();
        using var cts = new CancellationTokenSource();
        var run = Runner(server, host, TimeSpan.FromMilliseconds(100)).StartAndRunAsync(cts.Token);
        try
        {
            await WaitForAsync(s => s.Connection == "offline" && s.State == "idle"); // not "starting" for as long as it is offline
            Assert.NotEmpty(host.Applied); // the model runs with the local settings
            server.FailHeartbeats = false;
            await WaitForAsync(s => s.Connection == "connected" && s.State == "idle");
        }
        finally
        {
            cts.Cancel();
            await run;
        }
        AssertStopped();
    }

    /// <summary>Runs an agent until the end of the block, whatever happens in it.</summary>
    private static async Task WhileRunningAsync(AgentRunner runner, Func<Task> test)
    {
        using var cts = new CancellationTokenSource();
        var run = runner.RunAsync(cts.Token);
        try { await test(); }
        finally
        {
            cts.Cancel();
            await run;
        }
    }

    [Fact]
    public async Task Model_that_dies_while_idle_shows_and_costs_no_receipt()
    {
        var server = new FakeServer { Jobs = 0, Settings = (1, new { pollSeconds = 2 }) };
        var host = new HookHost();
        var tries = 0;
        await WhileRunningAsync(Runner(server, host, TimeSpan.FromMilliseconds(200)), async () =>
        {
            await WaitForAsync(s => s.Connection == "connected" && s.State == "idle");
            host.Restarting = () => { tries++; throw new InvalidOperationException("llama-server stopped: LIPA 16,62"); };
            host.Running = false;
            var down = await WaitForAsync(s => s.State == AgentRunner.NoModel && s.NextRetryAt is not null);
            Assert.Equal(("connected", AgentRunner.ModelNotStarted, 0), (down.Connection, down.LastError, down.Failed));
            server.Jobs = 1;
            var before = tries;
            await WaitUntilAsync(() => tries > before + 1);
            Assert.Equal(1, server.Jobs); // waits on the server
            host.Restarting = null;
            var up = await WaitForAsync(s => s.Read == 1 && s.State == "idle");
            Assert.Equal(((string?)null, 0), (up.LastError, up.Failed));
            Assert.Empty(server.Errors);
        });
    }

    /// <summary>Nothing is wrong with the receipt: the server hands it out again when the lease ends.</summary>
    [Fact]
    public async Task Scan_taken_as_the_model_dies_is_left_to_its_lease()
    {
        var host = new HookHost();
        var server = new FakeServer { OnNext = () => host.Running = false };
        host.Restarting = () => throw new InvalidOperationException("LIPA 16,62");
        var log = new StringWriter();
        await WhileRunningAsync(Runner(server, host, TimeSpan.FromMilliseconds(100), log: log), async () =>
        {
            await WaitUntilAsync(() => server.Jobs == 0);
            var down = await WaitForAsync(s => s.State == AgentRunner.NoModel && s.NextRetryAt is not null);
            Assert.Equal(0, down.Failed);
            host.Restarting = null;
            await WaitForAsync(s => s.State == "idle" && s.LastError is null);
        });
        Assert.Empty(server.Errors);
        Assert.Contains("hands it out again after 10 minutes", log.ToString());
        Assert.DoesNotContain("LIPA", log.ToString());
    }

    [Theory]
    [InlineData(1, true, 2, 1, 0)]  // dies once: started again, read
    [InlineData(2, true, 2, 0, 1)]  // dies each time: probably the receipt's doing, reported
    [InlineData(1, false, 1, 0, 0)] // can't be started again: left to its lease
    [InlineData(0, true, 1, 0, 1)]  // fails without dying: reported at once
    public async Task Scan_is_read_once_more_only_when_the_model_died(int deaths, bool restarts, int reads, int read, int failed)
    {
        var server = new FakeServer();
        var asked = 0;
        HookHost host = null!;
        host = new HookHost
        {
            OnRead = () =>
            {
                asked++;
                if (deaths > 0 && asked > deaths) return;
                if (deaths > 0) host.Running = false;
                throw new HttpRequestException("LIPA 16,62");
            },
        };
        if (!restarts) host.Restarting = () => throw new InvalidOperationException();
        await WhileRunningAsync(Runner(server, host, TimeSpan.FromSeconds(30)), async () =>
        {
            var after = await WaitForAsync(s => restarts ? s.Read + s.Failed == 1 && s.State == "idle" : s.State == AgentRunner.NoModel && s.NextRetryAt is not null);
            Assert.Equal((read, failed), (after.Read, after.Failed));
        });
        Assert.Equal(reads, asked);
        Assert.Equal(failed, server.Errors.Count);
        Assert.DoesNotContain(server.Errors, e => e.Contains("LIPA"));
    }

    [Fact]
    public async Task Model_is_started_again_also_while_the_server_is_unreachable()
    {
        var server = new FakeServer { FailHeartbeats = true };
        var tries = 0;
        var host = new HookHost { Running = false, Restarting = () => { tries++; throw new InvalidOperationException(); } };
        await WhileRunningAsync(Runner(server, host, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200)), async () =>
        {
            // Never less often than the heartbeats: without that limit the 8 tries would take 12 seconds.
            await WaitUntilAsync(() => tries >= 8);
            var down = await WaitForAsync(s => s.State == AgentRunner.NoModel && s.NextRetryAt is not null);
            Assert.Equal(("offline", AgentRunner.ModelNotStarted), (down.Connection, down.LastError));
            host.Restarting = null;
            var up = await WaitForAsync(s => s.State == "idle");
            Assert.Equal(("offline", (string?)null), (up.Connection, up.LastError));
        });
    }

    [Fact]
    public async Task Settings_that_cannot_be_read_show_and_the_last_good_ones_stay()
    {
        var server = new FakeServer { Jobs = 0, Settings = (1, new { pollSeconds = 2, threads = 3 }) };
        await WhileRunningAsync(Runner(server, new HookHost(), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100)), async () =>
        {
            await WaitForAsync(s => s.Threads == 3 && s.State == "idle");
            server.Settings = (2, new { pollSeconds = 5, threads = "many" });
            var broken = await WaitForAsync(s => s.LastError is not null);
            Assert.Equal((AgentRunner.SettingsNotRead, 2, 3, "connected"), (broken.LastError, broken.PollSeconds, broken.Threads, broken.Connection));
            server.Jobs = 1; // the agent works on, and the error stays while the settings are what they are
            Assert.Equal(AgentRunner.SettingsNotRead, (await WaitForAsync(s => s.Read == 1 && s.State == "idle")).LastError);
            server.Settings = (3, new { pollSeconds = 2, threads = 4 });
            Assert.Null((await WaitForAsync(s => s.Threads == 4 && s.State == "idle")).LastError);
        });
        Assert.Null(AgentStatusFile.Read(_dir)!.LastError);
    }

    [Fact]
    public async Task First_settings_that_cannot_be_read_do_not_keep_the_model_from_starting()
    {
        var host = new HookHost();
        var server = new FakeServer { Settings = (7, new { paused = "perhaps" }) };
        using var cts = new CancellationTokenSource();
        var run = Runner(server, host, TimeSpan.FromSeconds(30)).StartAndRunAsync(cts.Token);
        try { Assert.Equal(AgentRunner.SettingsNotRead, (await WaitForAsync(s => s.Read == 1 && s.State == "idle")).LastError); }
        finally
        {
            cts.Cancel();
            await run;
        }
        Assert.NotEmpty(host.Applied);
    }

    [Fact]
    public async Task Settings_the_model_does_not_start_with_show_and_are_tried_again()
    {
        var server = new FakeServer { Jobs = 0, Settings = (1, new { pollSeconds = 2 }) };
        var applied = 0;
        var restarts = 0;
        var host = new HookHost { OnApply = () => { if (++applied == 2) throw new TimeoutException("The local model did not start."); } };
        host.Restarting = () => { restarts++; return Task.CompletedTask; };
        using var cts = new CancellationTokenSource();
        var run = Runner(server, host, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(100)).StartAndRunAsync(cts.Token);
        try
        {
            await WaitUntilAsync(() => server.Heartbeats.Count >= 3); // two at the start, then the loop: from here on it never gives up
            server.Settings = (2, new { threads = 99, pollSeconds = 2 });
            var down = await WaitForAsync(s => s.State == AgentRunner.NoModel);
            Assert.Equal(AgentRunner.ModelNotStarted, down.LastError);
            var up = await WaitForAsync(s => s.State == "idle");
            Assert.Null(up.LastError);
            Assert.True(restarts > 0);
        }
        finally
        {
            cts.Cancel();
            await run;
        }
    }

    [Fact]
    public async Task Server_hears_from_the_agent_while_the_model_is_started_again()
    {
        var server = new FakeServer();
        var finish = new TaskCompletionSource();
        var host = new HookHost { Running = false, Restarting = () => finish.Task };
        using var cts = new CancellationTokenSource();
        var run = Runner(server, host, TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100)).RunAsync(cts.Token);
        try
        {
            await WaitUntilAsync(() => server.Heartbeats.Count(h => h.Contains("\"state\":\"starting\"")) >= 4); // the first can be the loop's own
            Assert.Equal(1, server.Jobs);
            finish.SetResult();
            await WaitForAsync(s => s.Read == 1);
        }
        finally
        {
            finish.TrySetResult();
            cts.Cancel();
            await run;
        }
    }

    [Fact]
    public async Task Heartbeat_that_breaks_as_the_read_ends_does_not_cost_the_result()
    {
        var server = new FakeServer();
        var finish = new TaskCompletionSource();
        var host = new HookHost { Reading = () => finish.Task };
        using var cts = new CancellationTokenSource();
        var run = Runner(server, host, TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100)).RunAsync(cts.Token);
        try
        {
            await WaitForAsync(s => s.State == "reading");
            var under = new TaskCompletionSource();
            server.OnHeartbeat = async ct =>
            {
                server.OnHeartbeat = null;
                under.SetResult();
                try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
                throw new InvalidOperationException("The connection broke.");
            };
            await under.Task.WaitAsync(TimeSpan.FromSeconds(10));
            finish.SetResult();
            Assert.Equal(0, (await WaitForAsync(s => s.Read + s.Failed == 1)).Failed);
        }
        finally
        {
            finish.TrySetResult();
            cts.Cancel();
            await run;
        }
    }

    [Fact]
    public async Task Strange_answer_at_the_start_is_not_called_a_model_error()
    {
        var server = new FakeServer { Jobs = 0, OnHeartbeat = _ => Task.FromResult<object>(new { hello = "world" }) };
        using var cts = new CancellationTokenSource();
        var run = Runner(server, new HookHost(), TimeSpan.FromMilliseconds(100)).StartAndRunAsync(cts.Token);
        try
        {
            var waiting = await WaitForAsync(s => s.NextRetryAt is not null);
            Assert.Null(waiting.LastError);
            server.OnHeartbeat = null;
            await WaitForAsync(s => s.Connection == "connected" && s.State == "idle");
        }
        finally
        {
            cts.Cancel();
            await run;
        }
    }

    [Fact]
    public async Task Ordinary_stop_gives_no_old_error_as_its_reason()
    {
        var runner = Runner(new FakeServer(), new HookHost { OnRead = () => throw new InvalidOperationException() }, TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource();
        var run = runner.RunAsync(cts.Token);
        Assert.NotNull((await WaitForAsync(s => s.Failed == 1 && s.State == "idle")).LastError);
        cts.Cancel();
        await run;
        AssertStopped();
        Assert.Null(AgentStatusFile.Read(_dir)!.LastError);
    }

    /// <summary>In a window or a service each of these would open a console of its own on Windows.</summary>
    [Fact]
    public void Programs_are_started_without_a_window()
    {
        var info = HiddenProgram.Info("/x/program", "a b", "c");
        Assert.True(info.CreateNoWindow);
        Assert.False(info.UseShellExecute);
        Assert.Equal(["a b", "c"], info.ArgumentList);
        // Nothing else in the agent starts a program by itself.
        var source = new DirectoryInfo(AppContext.BaseDirectory);
        while (source is not null && !File.Exists(Path.Combine(source.FullName, "ctrack.slnx"))) source = source.Parent;
        var others = Directory.GetFiles(Path.Combine(source!.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => f.Contains("Agent") && File.ReadAllText(f).Contains("new ProcessStartInfo("))
            .Select(Path.GetFileName);
        Assert.Equal(["Links.cs", "ServiceControl.cs"], others.Order()); // what the person sees: a page, a folder, the question for rights
    }

    [Fact]
    public void Missing_visual_cpp_files_are_named_before_the_model_is_started()
    {
        Assert.Null(LlamaServer.VisualCppProblem(_dir, _ => true));
        var problem = LlamaServer.VisualCppProblem(_dir, name => name != "vcruntime140_1.dll");
        Assert.Contains("Microsoft Visual C++ Redistributable (x64)", problem);
        Assert.Contains("https://aka.ms/vc14/vc_redist.x64.exe", problem);
        File.WriteAllText(Path.Combine(_dir, "vcruntime140_1.dll"), "");
        Assert.Null(LlamaServer.VisualCppProblem(_dir, name => name != "vcruntime140_1.dll")); // next to llama-server is as good
    }

    /// <summary>The bundle holds no agent.json, so unpacking a new version can't overwrite a pairing.</summary>
    [Fact]
    public void Settings_file_is_made_when_it_is_needed()
    {
        Assert.False(File.Exists(Path.Combine(AppContext.BaseDirectory, "agent.json")));
        var config = Config();
        config.Token = "ctra_first";
        config.Save();
        config.Token = "ctra_second";
        config.Save();
        Assert.Equal("ctra_second", Config().Token);
        Assert.Equal("agent.json", Path.GetFileName(Assert.Single(Directory.GetFiles(_dir))));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(config.Path));
    }

    [Fact]
    public async Task Pairing_in_a_terminal_is_refused_while_an_agent_runs()
    {
        using (InstanceLock.TryAcquire(_dir))
        {
            using var process = Agent("pair", "http://localhost:9", "ABCD-2345", "--config", Path.Combine(_dir, "agent.json"));
            var (exitCode, _, error) = await FinishAsync(process);
            Assert.Equal((4, SettingsChange.StopFirst), (exitCode, error.Trim())); // before the code is sent
        }
        using var free = Agent("pair", "http://localhost:9", "ABCD-2345", "--config", Path.Combine(_dir, "agent.json"));
        Assert.Equal(1, (await FinishAsync(free)).ExitCode); // no server there
    }

    [Fact]
    public void Pairing_code_is_not_used_when_the_token_could_not_be_saved()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess) return;
        MakeReadOnly();
        Assert.Null(SettingsChange.Begin(Config(), out var problem));
        Assert.Equal(SettingsChange.CannotSave, problem);
    }

    [Theory]
    [InlineData("\"C:\\Users\\Ana\\My Files\\račun č\\ctrack-agent.exe\" run --service", @"C:\Users\Ana\My Files\račun č")]
    [InlineData(@"C:\agent\ctrack-agent.exe run --service", @"C:\agent")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Windows_service_tells_its_folder(string? commandLine, string? folder) =>
        Assert.Equal(folder, new WindowsServiceManager(_ => new ServiceResult(0, ""), System32, () => commandLine).InstalledIn());

    [Theory]
    [InlineData("/opt/ctrack agent")]
    [InlineData("/home/ana/mapa č ž")]
    [InlineData("/opt/100% \"mine\" \\ yours")]
    public void Systemd_unit_tells_its_folder(string dir)
    {
        var unit = Path.Combine(_dir, "ctrack-agent.service");
        var manager = new SystemdServiceManager("ana", _ => new ServiceResult(0, ""), unit);
        Assert.Null(manager.InstalledIn());
        File.WriteAllText(unit, Unit("ana", dir));
        Assert.Equal(dir, manager.InstalledIn());
    }

    [Theory]
    [InlineData(@"C:\Old agent č", @"C:\New", true, true)]
    [InlineData(@"C:\Agent", @"c:\agent\", true, false)]
    [InlineData("/opt/a", "/opt/a/", false, false)]
    [InlineData("/opt/a", "/opt/A", false, true)]
    [InlineData(null, "/opt/a", false, false)]
    public void Service_of_another_folder_is_noticed(string? installedIn, string dir, bool windows, bool noticed) =>
        Assert.Equal(noticed ? $"The service runs from {installedIn}. Remove it there first." : null, ServiceFolder.Elsewhere(installedIn, dir, windows));

    [Theory]
    [InlineData(@"C:\Users\Ana\AppData\Local\ctrack-agent", false)]
    [InlineData(@"c:\users\ana\agent\", false)]
    [InlineData(@"C:\Program Files\ctrack-agent", false)]
    [InlineData(@"C:\Users\Public\ctrack-agent", true)]
    [InlineData(@"C:\Program Files of mine\agent", true)]
    [InlineData(@"C:\ctrack-agent", true)]
    [InlineData(@"D:\Tools\ctrack agent", true)]
    public void Folder_that_other_accounts_may_change_gets_a_warning(string dir, bool warned)
    {
        var warning = ServiceFolder.Risk(dir, @"C:\Users", [@"C:\Program Files", @"C:\Program Files (x86)"]);
        Assert.Equal(warned, warning is not null);
        if (warned) Assert.Contains(@"%LOCALAPPDATA%\ctrack-agent", warning);
    }

    [Fact]
    public async Task Broken_settings_file_ends_the_agent_with_a_plain_text_also_in_the_log()
    {
        var path = Path.Combine(_dir, "agent.json");
        File.WriteAllText(path, "{ \"token\": \"ctra_SECRET");
        using (var terminal = Agent("status", "--config", path))
        {
            var (exitCode, output, error) = await FinishAsync(terminal);
            Assert.Equal((2, AgentConfig.Unreadable), (exitCode, error.Trim()));
            Assert.DoesNotContain("SECRET", output);
        }
        if (OperatingSystem.IsWindows()) return; // there "--service" waits for the service manager
        using var service = Agent("run", "--service", "--config", path);
        Assert.Equal(2, (await FinishAsync(service)).ExitCode); // systemd doesn't start it again
        var log = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(_dir, "logs"))));
        Assert.Contains(AgentConfig.Unreadable, log);
        Assert.DoesNotContain("SECRET", log);
    }

    /// <summary>`sc stop` and `sc delete` answer before the service has stopped or is gone.</summary>
    [Fact]
    public void Uninstall_returns_when_the_service_is_gone()
    {
        const string running = "STATE : 4 RUNNING", stopping = "STATE : 3 STOP_PENDING", stopped = "STATE : 1 STOPPED";
        var (state, looks, done) = (running, 0, new List<string>());
        ServiceResult Windows(ServiceCommand c)
        {
            done.Add(c.Arguments[0]);
            if (c.Arguments[0] == "query") return new(state.Length == 0 ? 1060 : 0, state);
            if (c.Arguments[0] == "stop") state = stopping;
            else Assert.Equal(stopped, state); // deleted only after it has stopped
            looks = 0;
            return new(0, "");
        }
        void Pause() { if (++looks == 3) state = state == stopping ? stopped : ""; }
        Assert.Null(ServiceManager.RunUninstall(new WindowsServiceManager(Windows, System32), Windows, Pause));
        Assert.Equal("", state);
        Assert.Equal("query", done[^1]);

        // One that doesn't stop is not deleted, and it is said.
        state = running;
        done.Clear();
        Assert.Contains("did not stop", ServiceManager.RunUninstall(new WindowsServiceManager(Windows, System32), Windows, () => { }));
        Assert.DoesNotContain("delete", done);
    }

    /// <summary>What ends llama-server when the app or a terminal agent is killed: Windows closes the handle then.</summary>
    [Fact]
    public async Task Closing_the_job_object_ends_the_programs_in_it()
    {
        if (!OperatingSystem.IsWindows()) return;
        var job = WindowsJob.CreateKillOnClose();
        Assert.NotEqual(IntPtr.Zero, job);
        using var child = Process.Start(new ProcessStartInfo("ping", ["-n", "60", "127.0.0.1"]) { RedirectStandardOutput = true })!;
        try
        {
            Assert.True(WindowsJob.Add(job, child));
            Assert.False(child.WaitForExit(1000));
            Assert.True(CloseHandle(job));
            using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await child.WaitForExitAsync(soon.Token);
        }
        finally { if (!child.HasExited) child.Kill(); }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    private void AssertStopped()
    {
        var status = AgentStatusFile.Read(_dir)!;
        Assert.Equal("stopped", status.State);
        Assert.Null(status.NextRetryAt);
        Assert.False(AgentStatusFile.IsLive(status, DateTime.UtcNow, _ => true));
    }

    private static CtrackClient Client(FakeServer server) => new(new HttpClient(server) { BaseAddress = new Uri("http://localhost/") }, "ctra_test");

    private AgentRunner Runner(FakeServer server, IModelHost host, TimeSpan retry, TimeSpan? heartbeat = null, TextWriter? log = null) =>
        new(Client(server), host, Config(), log ?? TextWriter.Null) { RetryDelay = retry, HeartbeatInterval = heartbeat ?? TimeSpan.FromSeconds(60), StatusRefresh = heartbeat ?? TimeSpan.FromSeconds(30) };

    /// <summary>The /agent API, in memory, with failures on demand.</summary>
    internal sealed class FakeServer : HttpMessageHandler
    {
        /// <summary>Scans left to hand out.</summary>
        public int Jobs { get; set; } = 1;
        /// <summary>How many result or error posts fail as if the server were down.</summary>
        public int FailSubmits { get; set; }
        /// <summary>What the failing posts are answered with; null: the connection is refused.</summary>
        public HttpStatusCode? SubmitAnswer { get; init; }
        /// <summary>The failing posts get no answer in the time allowed.</summary>
        public bool SubmitsTimeOut { get; init; }
        /// <summary>Error reports always arrive.</summary>
        public bool OnlyResultsFail { get; init; }
        /// <summary>The results posted, also those that failed, and when.</summary>
        public ConcurrentQueue<string> Results { get; } = new();
        public ConcurrentQueue<DateTime> ResultTimes { get; } = new();
        public volatile bool Revoked;
        public volatile bool FailHeartbeats;
        public (int Version, object Values) Settings { get; set; } = (1, new { });
        /// <summary>Runs instead of the usual answer to a heartbeat.</summary>
        public Func<CancellationToken, Task<object>>? OnHeartbeat { get; set; }
        /// <summary>What is handed out; a small white photo if nothing is set.</summary>
        public (string ContentType, byte[] File)? Scan { get; set; }
        /// <summary>Runs as a scan is handed out.</summary>
        public Action? OnNext { get; init; }
        /// <summary>The errors reported for scans.</summary>
        public ConcurrentQueue<string> Errors { get; } = new();
        /// <summary>The status posted with each heartbeat.</summary>
        public ConcurrentQueue<string> Heartbeats { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (Revoked) return Answer(HttpStatusCode.Unauthorized);
            if (path == "/agent/heartbeat")
            {
                if (FailHeartbeats) throw new HttpRequestException("Connection refused");
                Heartbeats.Enqueue(await request.Content!.ReadAsStringAsync(ct));
                if (OnHeartbeat is { } other) return Answer(HttpStatusCode.OK, await other(ct));
                return Answer(HttpStatusCode.OK, new { settingsVersion = Settings.Version, settings = Settings.Values });
            }
            if (path == "/agent/jobs/next")
            {
                if (Jobs == 0) return Answer(HttpStatusCode.NoContent);
                OnNext?.Invoke();
                Jobs--;
                if (Scan is { } scan) return Answer(HttpStatusCode.OK, new AgentJob(Guid.NewGuid(), scan.ContentType, Convert.ToBase64String(scan.File)));
                using var image = new Mat(60, 40, MatType.CV_8UC3, Scalar.White);
                return Answer(HttpStatusCode.OK, new AgentJob(Guid.NewGuid(), "image/jpeg", Convert.ToBase64String(image.ToBytes(".jpg"))));
            }
            if (path.EndsWith("/error")) Errors.Enqueue(await request.Content!.ReadAsStringAsync(ct));
            else
            {
                ResultTimes.Enqueue(DateTime.UtcNow);
                Results.Enqueue($"{path} {await request.Content!.ReadAsStringAsync(ct)}");
            }
            if (FailSubmits > 0 && !(OnlyResultsFail && path.EndsWith("/error")))
            {
                FailSubmits--;
                if (SubmitsTimeOut) throw new TaskCanceledException("LIPA 16,62");
                if (SubmitAnswer is { } refused) return Answer(refused, "LIPA 16,62");
                throw new HttpRequestException("Connection refused: LIPA 16,62");
            }
            return Answer(HttpStatusCode.NoContent);
        }

        private static HttpResponseMessage Answer(HttpStatusCode code, object? body = null) =>
            new(code) { Content = body is null ? null : JsonContent.Create(body) };
    }

    internal sealed class HookHost : IModelHost, IReceiptModel
    {
        public Action? OnRead { get; init; }
        /// <summary>Reading lasts until this is done.</summary>
        public Func<Task>? Reading { get; init; }
        public Action? OnApply { get; init; }
        /// <summary>The threads the model was started with, each time.</summary>
        public ConcurrentQueue<int?> Applied { get; } = new();
        public IReceiptModel Model => this;
        public string ModelName => "fake-model";
        public Task ApplyAsync(int? threads, int? contextSize, CancellationToken ct)
        {
            OnApply?.Invoke();
            Applied.Enqueue(threads);
            return Task.CompletedTask;
        }
        /// <summary>Set to false: the model's process has ended.</summary>
        public volatile bool Running = true;
        public bool IsRunning => Running;
        /// <summary>What starting a stopped model does, besides that it runs afterwards.</summary>
        public Func<Task>? Restarting { get; set; }
        public async Task EnsureRunningAsync(CancellationToken ct)
        {
            if (Restarting is not null) await Restarting();
            Running = true;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public async Task<ReceiptResult> ReadAsync(byte[] jpeg, string? text, CancellationToken ct)
        {
            OnRead?.Invoke();
            if (Reading is not null) await Reading();
            return new ReceiptResult("LIPA", null, 1662, "EUR", [new ResultLine("KRUH", 1, 1662)]);
        }
        public Task<DateOnly?> ReadDateAsync(byte[] jpeg, CancellationToken ct) => Task.FromResult<DateOnly?>(null);
    }

    private static async Task WaitUntilAsync(Func<bool> ready)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!ready())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("It did not happen");
            await Task.Delay(20);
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
