using System.Net;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Ctrack.ReceiptAgent;
using Ctrack.ReceiptAgent.Desktop;
using Path = System.IO.Path;

[assembly: AvaloniaTestApplication(typeof(Ctrack.Tests.HeadlessApp))]

namespace Ctrack.Tests;

/// <summary>The app without a screen, but really drawn (Skia).</summary>
public static class HeadlessApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>The desktop app of the receipt agent (ctrack-agent-gui). Everything shown here is made up.</summary>
public sealed class DesktopAppTests : IDisposable
{
    private const string Token = "ctra_SECRET-made-up-token";
    private const string HttpsOnly = "Use the https:// address of your ctrack server.";
    private readonly string _dir = Directory.CreateTempSubdirectory("ctrack-gui-").FullName;
    private readonly FakeServices _services = new();
    private readonly List<string> _serviceCommands = [];
    private string? _serviceError;

    public void Dispose() => Directory.Delete(_dir, true);

    private string ConfigPath => Path.Combine(_dir, "agent.json");

    private void Pair(string token = Token)
    {
        var config = AgentConfig.Load(ConfigPath);
        config.ServerUrl = "https://budget.example.com";
        config.Token = token;
        config.Save();
    }

    private static AgentStatus Status(string connection = "connected", string state = "idle", string runMode = "service") =>
        new(connection, state, 12, 1, 74.2, null, null, "Qwen3VL-2B-Instruct-Q4_K_M", 10, 0, 8192, false, "0.3.0", runMode,
            Environment.ProcessId, DateTime.UtcNow);

    private MainViewModel Main(AgentHost? host = null) => new(ConfigPath, host ?? new AgentHost(ConfigPath), _services, action =>
    {
        _serviceCommands.Add(action);
        if (_serviceError is null) _services.State = action switch
        {
            "uninstall" => ServiceState.NotInstalled, "stop" => ServiceState.Stopped, _ => ServiceState.Running,
        };
        return Task.FromResult(_serviceError);
    });

    private AgentHost Host(AgentDesktopTests.FakeServer server, IModelHost? model = null) => new(ConfigPath,
        (_, _) => model ?? new AgentDesktopTests.HookHost(),
        config => new CtrackClient(new HttpClient(server, disposeHandler: false) { BaseAddress = new Uri("http://localhost/") }, config.Token));

    private static async Task UntilAsync(Func<bool> ready)
    {
        for (var i = 0; i < 200 && !ready(); i++) await Task.Delay(50);
        Assert.True(ready());
    }

    // ---------- pairing ----------

    [Theory]
    [InlineData("https://ctrack.example.com/", null)]
    [InlineData(" https://ctrack.example.com ", null)]
    [InlineData("http://localhost:5080", null)]
    [InlineData("http://ctrack.example.com", HttpsOnly)]
    [InlineData("http://localhost.example.com", HttpsOnly)]
    [InlineData("ctrack.example.com", HttpsOnly)]
    [InlineData("https://", HttpsOnly)]
    [InlineData("https://ctrack example", HttpsOnly)]
    [InlineData("", HttpsOnly)]
    public async Task Pairing_address_is_validated_like_the_cli(string address, string? problem)
    {
        Assert.Equal(problem, PairingViewModel.Validate(address));
        var server = new PairingServer();
        var pairing = Pairing(server);
        pairing.ServerUrl = address;
        pairing.Code = "ABCD-2345";
        Assert.Equal(problem is null, await pairing.PairAsync(CancellationToken.None));
        Assert.Equal(problem, pairing.Error);
        Assert.Equal(problem is null ? 1 : 0, server.Requests); // refused before any request
        if (problem is null) Assert.Equal(address.Trim().TrimEnd('/'), AgentConfig.Load(ConfigPath).ServerUrl);
    }

    private PairingViewModel Pairing(PairingServer server) => new(ConfigPath, url =>
        new CtrackClient(new HttpClient(server, disposeHandler: false) { BaseAddress = new Uri(url + "/") }, null));

    [Fact]
    public async Task Pairing_saves_the_token_and_keeps_the_other_settings()
    {
        File.WriteAllText(ConfigPath, """{ "pollSeconds": 33 }""");
        // What the old token left behind must not colour the new pairing.
        AgentStatusFile.Write(_dir, Status(state: AgentStatusFile.Stopped) with { LastError = AgentRunner.TokenRefused });
        var pairing = Pairing(new PairingServer());
        pairing.ServerUrl = "https://ctrack.example.com";
        pairing.Code = " ABCD-2345 ";
        pairing.ComputerName = "Home PC";
        Assert.True(await pairing.PairAsync(CancellationToken.None));
        var config = AgentConfig.Load(ConfigPath);
        Assert.Equal((Token, 33), (config.Token, config.PollSeconds));
        Assert.Equal("", pairing.Code);

        var main = Main();
        await main.RefreshAsync();
        Assert.Equal(Indicator.Grey, main.Indicator);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "", "The pairing code is invalid or has expired.")]
    [InlineData(HttpStatusCode.InternalServerError, "", "The server answered with an error (500). Try again later.")]
    [InlineData(HttpStatusCode.NotFound, "", "No Talerino server answers at this address. Check it.")]
    [InlineData(HttpStatusCode.OK, "<!doctype html>", "No Talerino server answers at this address. Check it.")]
    [InlineData(null, "", "The server could not be reached. Check the address and your connection.")]
    public async Task Pairing_errors_are_in_plain_words(HttpStatusCode? answer, string body, string shown)
    {
        var pairing = Pairing(new PairingServer { Status = answer, Body = body });
        pairing.ServerUrl = "https://ctrack.example.com";
        pairing.Code = "ABCD-2345";
        Assert.False(await pairing.PairAsync(CancellationToken.None));
        Assert.Equal(shown, pairing.Error);
        Assert.False(pairing.Busy);
        Assert.Equal("", AgentConfig.Load(ConfigPath).Token);
    }

    /// <summary>A code works once: don't use it up when the token can't be kept.</summary>
    [Fact]
    public async Task Pairing_makes_no_request_without_a_code_or_when_the_settings_cannot_be_saved()
    {
        var server = new PairingServer();
        var pairing = Pairing(server);
        pairing.ServerUrl = "https://ctrack.example.com";
        Assert.False(await pairing.PairAsync(CancellationToken.None));
        Assert.Contains("pairing code", pairing.Error);
        File.WriteAllText(ConfigPath, "{ broken");
        pairing.Code = "ABCD-2345";
        Assert.False(await pairing.PairAsync(CancellationToken.None));
        Assert.Contains("agent.json", pairing.Error);
        Assert.Equal(0, server.Requests);
    }

    private sealed class PairingServer : HttpMessageHandler
    {
        public HttpStatusCode? Status { get; init; } = HttpStatusCode.OK;
        public string Body { get; init; } = JsonSerializer.Serialize(new { agentId = Guid.NewGuid(), token = Token });
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            return Status is { } code
                ? Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(Body) })
                : throw new HttpRequestException("No such host is known.");
        }
    }

    // ---------- status ----------

    [Fact]
    public async Task Indicator_follows_the_status_file()
    {
        var main = Main();
        await main.RefreshAsync();
        Assert.Equal((Indicator.Red, "Not paired"), (main.Indicator, main.IndicatorText));

        Pair();
        await main.RefreshAsync();
        Assert.Equal((Indicator.Grey, "Stopped"), (main.Indicator, main.IndicatorText));

        AgentStatusFile.Write(_dir, Status());
        await main.RefreshAsync();
        Assert.Equal((Indicator.Green, "Connected"), (main.Indicator, main.IndicatorText));

        var retry = DateTime.UtcNow.AddMinutes(5);
        AgentStatusFile.Write(_dir, Status("offline") with { NextRetryAt = retry });
        await main.RefreshAsync();
        Assert.Equal(Indicator.Amber, main.Indicator);
        Assert.Contains(retry.ToLocalTime().ToString("HH:mm"), main.IndicatorText);

        AgentStatusFile.Write(_dir, Status("connecting", "starting"));
        await main.RefreshAsync();
        Assert.Equal(Indicator.Amber, main.Indicator);

        // Killed: the file still says connected.
        AgentStatusFile.Write(_dir, Status() with { UpdatedAt = DateTime.UtcNow.AddMinutes(-3) });
        await main.RefreshAsync();
        Assert.Equal(Indicator.Grey, main.Indicator);

        AgentStatusFile.Write(_dir, Status(state: AgentStatusFile.Stopped) with { LastError = AgentRunner.TokenRefused });
        await main.RefreshAsync();
        Assert.Equal(Indicator.Red, main.Indicator);
        Assert.Contains("pair again", main.Problem, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Agent_without_a_running_model_is_not_green()
    {
        Pair();
        var main = Main();
        var retry = DateTime.UtcNow.AddMinutes(1);
        AgentStatusFile.Write(_dir, Status(state: AgentRunner.NoModel) with { LastError = AgentRunner.ModelNotStarted, NextRetryAt = retry });
        await main.RefreshAsync();
        Assert.Equal(Indicator.Amber, main.Indicator);
        Assert.Contains(retry.ToLocalTime().ToString("HH:mm"), main.IndicatorText);
        Assert.Contains(AgentRunner.ModelNotStarted, main.Problem);
        AgentStatusFile.Write(_dir, Status(state: "starting"));
        await main.RefreshAsync();
        Assert.Equal(Indicator.Amber, main.Indicator);
    }

    [Fact]
    public async Task Refusal_is_forgotten_after_unpairing_and_pairing_again()
    {
        Pair();
        var server = new AgentDesktopTests.FakeServer { Revoked = true };
        var host = Host(server);
        var main = Main(host);
        await main.RefreshAsync();
        await main.Start.RunAsync();
        await UntilAsync(() => !host.IsRunning);
        await main.RefreshAsync();
        Assert.Equal(Indicator.Red, main.Indicator);

        await main.ConfirmUnpair.RunAsync();
        var pairing = Pairing(new PairingServer());
        pairing.ServerUrl = "https://ctrack.example.com";
        pairing.Code = "ABCD-2345";
        Assert.True(await pairing.PairAsync(CancellationToken.None));
        await main.RefreshAsync();
        Assert.Null(main.Problem);
        Assert.Equal(Indicator.Grey, main.Indicator);
    }

    /// <summary>Starting or stopping, or restarting after a failure: the service will want the folder.</summary>
    [Fact]
    public async Task Service_that_is_changing_state_is_what_start_and_stop_mean()
    {
        Pair();
        _services.State = ServiceState.Unknown;
        var host = Host(new AgentDesktopTests.FakeServer { Jobs = 0 });
        var main = Main(host);
        await main.RefreshAsync();
        Assert.True(main.Stop.CanExecute(null));
        await main.Start.RunAsync();
        Assert.False(host.IsRunning);
        Assert.Equal(["start"], _serviceCommands);
        _services.State = ServiceState.Unknown;
        await main.RefreshAsync();
        main.AskServiceNow();
        await main.RefreshAsync();
        await main.Stop.RunAsync();
        Assert.Equal(["start", "stop"], _serviceCommands);
    }

    /// <summary>The first look at the service can take seconds; until then nobody knows whose agent this is.</summary>
    [Fact]
    public async Task Nothing_is_done_to_the_service_before_its_state_is_known()
    {
        Pair();
        _services.State = ServiceState.Running;
        var host = Host(new AgentDesktopTests.FakeServer { Jobs = 0 });
        foreach (var command in new Func<MainViewModel, Command>[] { m => m.Start, m => m.Stop, m => m.RemoveService })
            Assert.False(command(Main(host)).CanExecute(null));
        await Main(host).Start.RunAsync();
        await Main(host).Stop.RunAsync();
        Assert.Empty(_serviceCommands);
        Assert.False(host.IsRunning);
        var main = Main(host);
        await main.RefreshAsync();
        await main.Stop.RunAsync();
        Assert.Equal(["stop"], _serviceCommands);
    }

    [Fact]
    public async Task Status_shows_who_runs_the_agent_and_only_what_can_be_done()
    {
        Pair();
        var main = Main();
        await main.RefreshAsync();
        Assert.Equal("Stopped", main.RunMode);
        Assert.True(main.Start.CanExecute(null));
        Assert.False(main.Stop.CanExecute(null));

        AgentStatusFile.Write(_dir, Status(runMode: "cli"));
        await main.RefreshAsync();
        Assert.Contains("terminal", main.RunMode);
        Assert.False(main.Start.CanExecute(null));
        Assert.False(main.Stop.CanExecute(null)); // not ours to stop

        AgentStatusFile.Write(_dir, Status());
        _services.State = ServiceState.Running;
        var fresh = Main();
        await fresh.RefreshAsync();
        Assert.Equal("Background service", fresh.RunMode);
        Assert.True(fresh.Stop.CanExecute(null));
        Assert.False(fresh.InstallService.CanExecute(null));
        Assert.True(fresh.RemoveService.CanExecute(null));
    }

    [Fact]
    public async Task Log_shows_the_last_500_lines_of_today_and_follows()
    {
        Pair();
        var logs = Directory.CreateDirectory(Path.Combine(_dir, "logs")).FullName;
        var today = Path.Combine(logs, $"agent-{DateTime.Now:yyyy-MM-dd}.log");
        File.WriteAllLines(today, Enumerable.Range(1, 600).Select(i => $"2026-12-22 10:00:00 line {i}"));
        var main = Main();
        await main.RefreshAsync();
        Assert.Equal(500, main.LogLines.Count);
        Assert.Equal("10:00:00 line 600", main.LogLines[^1]);

        File.AppendAllText(today, "2026-12-22 10:00:01 10:00:01 connected to č\n2026-12-22 10:00:02 half");
        await main.RefreshAsync();
        Assert.Equal(500, main.LogLines.Count);
        Assert.Equal("10:00:01 connected to č", main.LogLines[^1]); // one time is enough; a half line waits
        File.AppendAllText(today, " a line\n");
        await main.RefreshAsync();
        Assert.Equal("10:00:02 half a line", main.LogLines[^1]);

        File.WriteAllText(today, "2026-12-22 11:00:00 new file\n");
        await main.RefreshAsync();
        Assert.Equal(["11:00:00 new file"], main.LogLines);
    }

    // ---------- running ----------

    [Fact]
    public async Task Start_refuses_when_another_agent_holds_the_lock()
    {
        Pair();
        using var held = InstanceLock.TryAcquire(_dir);
        var host = Host(new AgentDesktopTests.FakeServer());
        await host.StartAsync();
        Assert.False(host.IsRunning);
        var main = Main(host);
        await main.RefreshAsync();
        await main.Start.RunAsync();
        Assert.False(host.IsRunning);
        Assert.Equal("The background service is already running this agent.", main.Message);
    }

    [Fact]
    public async Task Agent_runs_in_the_app_and_stops()
    {
        Pair();
        var host = Host(new AgentDesktopTests.FakeServer { Jobs = 1 });
        var main = Main(host);
        await main.RefreshAsync();
        await main.Start.RunAsync();
        Assert.True(host.IsRunning);
        Assert.Null(main.Message);
        await UntilAsync(() => AgentStatusFile.Read(_dir) is { Read: 1, State: "idle" });
        await main.RefreshAsync();
        Assert.Equal((Indicator.Green, "Running while I'm signed in"), (main.Indicator, main.RunMode));
        Assert.Null(InstanceLock.TryAcquire(_dir));
        Assert.Contains(main.LogLines, l => l.Contains("read scan"));

        await main.Stop.RunAsync();
        Assert.False(host.IsRunning);
        Assert.Equal((Indicator.Grey, "Stopped"), (main.Indicator, main.RunMode));
        using (var free = InstanceLock.TryAcquire(_dir)) Assert.NotNull(free);
        await main.Start.RunAsync(); // and again
        Assert.True(host.IsRunning);
        await host.StopAsync();
    }

    [Fact]
    public async Task Model_that_cannot_start_is_shown_instead_of_the_old_status()
    {
        Pair();
        AgentStatusFile.Write(_dir, Status(runMode: "app")); // of a run that was killed a moment ago
        var host = Host(new AgentDesktopTests.FakeServer(), new AgentDesktopTests.HookHost
        {
            OnApply = () => throw new FileNotFoundException("The model was not found at /x/model.gguf. Is the bundle complete?"),
        });
        var main = Main(host);
        Assert.Null(await host.StartAsync());
        await UntilAsync(() => !host.IsRunning);
        await main.RefreshAsync();
        Assert.Equal(Indicator.Grey, main.Indicator);
        Assert.Equal("The model was not found at /x/model.gguf. Is the bundle complete?", main.Problem);
        using var free = InstanceLock.TryAcquire(_dir);
        Assert.NotNull(free);
    }

    [Fact]
    public async Task Refused_token_is_shown_in_red_and_the_token_nowhere()
    {
        Pair();
        var host = Host(new AgentDesktopTests.FakeServer { Revoked = true });
        var main = Main(host);
        await host.StartAsync();
        await UntilAsync(() => !host.IsRunning);
        await main.RefreshAsync();
        Assert.Equal(Indicator.Red, main.Indicator);
        Assert.DoesNotContain(Token, string.Join('\n', main.LogLines) + main.Problem + main.Message + main.IndicatorText
            + File.ReadAllText(Path.Combine(_dir, AgentStatusFile.FileName)));
    }

    [Fact]
    public async Task Service_is_installed_started_stopped_and_removed_through_the_cli()
    {
        Pair();
        var host = Host(new AgentDesktopTests.FakeServer { Jobs = 0 });
        var main = Main(host);
        await main.RefreshAsync();
        await main.Start.RunAsync();
        await main.InstallService.RunAsync();
        Assert.False(host.IsRunning); // it would hold the lock against the service
        await main.Stop.RunAsync();
        Assert.Equal(ServiceState.Stopped, main.Service);
        await main.Start.RunAsync();
        Assert.False(host.IsRunning); // an installed service is what runs
        await main.RemoveService.RunAsync();
        Assert.Equal(["install", "stop", "start", "uninstall"], _serviceCommands);
        Assert.Equal(ServiceState.NotInstalled, main.Service);
    }

    [Fact]
    public async Task Failed_service_installation_says_why_and_the_agent_goes_on()
    {
        Pair();
        _serviceError = "Administrator rights are needed for this.";
        var host = Host(new AgentDesktopTests.FakeServer { Jobs = 0 });
        var main = Main(host);
        await main.RefreshAsync();
        await main.Start.RunAsync();
        await main.InstallService.RunAsync();
        Assert.Equal(_serviceError, main.Message);
        Assert.True(host.IsRunning);
        await host.StopAsync();
    }

    [Fact]
    public void Service_commands_ask_for_administrator_rights()
    {
        var windows = ServiceControl.Elevated("install", @"C:\My Files\agent\ctrack-agent.exe", windows: true);
        Assert.Equal(("runas", true), (windows.Verb, windows.UseShellExecute));
        Assert.Equal(@"C:\My Files\agent\ctrack-agent.exe", windows.FileName);
        Assert.Equal(["service", "install"], windows.ArgumentList);
        var linux = ServiceControl.Elevated("stop", "/opt/my agent/ctrack-agent", windows: false);
        Assert.Equal("/usr/bin/pkexec", linux.FileName);
        Assert.Equal(["/opt/my agent/ctrack-agent", "service", "stop"], linux.ArgumentList);
    }

    /// <summary>pkexec says who asked only by number; without it the service would be refused as root's.</summary>
    [Fact]
    public void Service_installed_through_pkexec_runs_as_the_person_who_asked()
    {
        string User(string uid) => ServiceManager.InstallingUser(name => name == "PKEXEC_UID" ? uid : null, "root", id => id == "1000" ? "ana" : null);
        Assert.Equal("ana", User("1000"));
        Assert.Equal("1234", User("1234")); // systemd takes a number too
        Assert.Throws<InvalidOperationException>(() => new SystemdServiceManager(User("0")).InstallCommands("/opt/c/ctrack-agent", "/opt/c"));
        if (OperatingSystem.IsLinux()) Assert.Equal("root", ServiceManager.UserName("0"));
    }

    [Theory]
    [InlineData("/home/ana/Downloads/ctrack-agent-0.3.0-linux-x64", true)]
    [InlineData("/home/ana/ctrack-agent", false)]
    public void Folder_that_is_not_permanent_gets_a_warning(string folder, bool warned) =>
        Assert.Equal(warned, MainViewModel.FolderProblem(folder) is not null);

    [Fact]
    public async Task Service_of_another_folder_is_named_and_left_alone()
    {
        Pair();
        _services.State = ServiceState.Running;
        _services.Folder = Path.Combine(_dir, "old agent č");
        var main = Main();
        await main.RefreshAsync();
        Assert.Equal($"The service runs from {_services.Folder}. Remove it there first.", main.ServiceElsewhere);
        Assert.False(main.Start.CanExecute(null));
        Assert.False(main.InstallService.CanExecute(null));
        Assert.False(main.Stop.CanExecute(null)); // not the agent of this folder
        Assert.Equal("Stopped", main.RunMode);
        await main.Start.RunAsync();
        Assert.Empty(_serviceCommands);

        _services.Folder = _dir;
        main.AskServiceNow();
        await main.RefreshAsync();
        Assert.Null(main.ServiceElsewhere);
        Assert.True(main.Stop.CanExecute(null));
    }

    [Fact]
    public async Task Pairing_waits_until_no_agent_runs_in_the_folder()
    {
        var server = new PairingServer();
        var pairing = Pairing(server);
        pairing.ServerUrl = "https://ctrack.example.com";
        pairing.Code = "ABCD-2345";
        using (InstanceLock.TryAcquire(_dir))
        {
            Assert.False(await pairing.PairAsync(CancellationToken.None));
            Assert.Equal((SettingsChange.StopFirst, 0), (pairing.Error, server.Requests));
        }
        Assert.True(await pairing.PairAsync(CancellationToken.None));

        var main = Main();
        await main.RefreshAsync();
        using (InstanceLock.TryAcquire(_dir)) await main.ConfirmUnpair.RunAsync();
        Assert.Equal(SettingsChange.StopFirst, main.Message);
        Assert.Equal(Token, AgentConfig.Load(ConfigPath).Token);
    }

    [Fact]
    public async Task Unpairing_forgets_the_token_but_not_under_a_running_service()
    {
        Pair();
        _services.State = ServiceState.Running;
        AgentStatusFile.Write(_dir, Status());
        var main = Main();
        await main.RefreshAsync();
        await main.ConfirmUnpair.RunAsync();
        Assert.Equal(Token, AgentConfig.Load(ConfigPath).Token);
        Assert.Contains("Stop", main.Message);

        _services.State = ServiceState.NotInstalled;
        File.Delete(Path.Combine(_dir, AgentStatusFile.FileName));
        main = Main();
        await main.RefreshAsync();
        await main.Unpair.RunAsync();
        Assert.True(main.AskingToUnpair); // asks first
        Assert.Equal(Token, AgentConfig.Load(ConfigPath).Token);
        await main.ConfirmUnpair.RunAsync();
        var config = AgentConfig.Load(ConfigPath);
        Assert.Equal(("", "https://budget.example.com"), (config.Token, config.ServerUrl));
        Assert.Equal(Indicator.Red, main.Indicator);
    }

    [Fact]
    public async Task Half_written_status_does_not_flash_as_stopped()
    {
        Pair();
        _services.State = ServiceState.Running;
        _services.Folder = _dir;
        AgentStatusFile.Write(_dir, Status());
        var main = Main();
        await main.RefreshAsync();
        Assert.Equal(Indicator.Green, main.Indicator);
        File.WriteAllText(Path.Combine(_dir, AgentStatusFile.FileName), "{ \"connection\": \"conn");
        await main.RefreshAsync();
        Assert.Equal((Indicator.Green, "12"), (main.Indicator, main.Read));
        await main.RefreshAsync(); // not half written: broken
        Assert.Equal(Indicator.Grey, main.Indicator);
    }

    [Fact]
    public void Second_start_asks_the_first_window_to_come_forward()
    {
        using (var first = SingleWindow.TryTake(_dir))
        {
            Assert.False(first!.WasAsked());
            Assert.Null(SingleWindow.TryTake(_dir));
            Assert.True(first.WasAsked());
            Assert.False(first.WasAsked()); // once
            Assert.Null(SingleWindow.TryTake(_dir));
        }
        using var next = SingleWindow.TryTake(_dir);
        Assert.False(next!.WasAsked()); // that was for the window before
        using var agent = InstanceLock.TryAcquire(_dir);
        Assert.NotNull(agent); // the agent's own lock is another
    }

    // ---------- the window ----------

    private (MainWindow Window, ShellViewModel Shell) Open(AgentHost? host = null)
    {
        var main = Main(host);
        var shell = new ShellViewModel(ConfigPath, new PairingViewModel(ConfigPath) { ComputerName = "Home PC" }, main);
        var window = new MainWindow { DataContext = shell, KeepsRunning = () => host?.IsRunning == true };
        window.Show();
        return (window, shell);
    }

    private static bool Shows<T>(Window window) where T : Visual
    {
        Dispatcher.UIThread.RunJobs();
        return window.GetVisualDescendants().OfType<T>().Any(v => v.IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public async Task Main_window_shows_pairing_until_paired()
    {
        File.WriteAllText(ConfigPath, "{}");
        var (window, shell) = Open();
        Assert.Equal("Talerino receipt agent", window.Title);
        await shell.RefreshAsync();
        Assert.True(Shows<PairingView>(window));
        Assert.False(Shows<MainView>(window));

        Pair();
        await shell.RefreshAsync();
        Assert.True(Shows<MainView>(window));
        Assert.False(Shows<PairingView>(window));

        await shell.Main.ConfirmUnpair.RunAsync();
        Assert.True(Shows<PairingView>(window));
        Assert.Contains("revoke", shell.Pairing.Notice, StringComparison.OrdinalIgnoreCase);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Broken_settings_file_is_explained_and_not_overwritten()
    {
        File.WriteAllText(ConfigPath, "{ \"token\": \"" + Token);
        var (window, shell) = Open();
        await shell.RefreshAsync();
        var problem = Assert.IsType<ProblemViewModel>(shell.Page);
        Assert.Contains("agent.json", problem.Text);
        Assert.DoesNotContain(Token, problem.Text);
        Pair_by_hand();
        await shell.RefreshAsync();
        Assert.True(Shows<MainView>(window));
        window.Close();

        void Pair_by_hand() => File.WriteAllText(ConfigPath, $$"""{ "serverUrl": "https://budget.example.com", "token": "{{Token}}" }""");
    }

    [AvaloniaFact]
    public async Task Closing_the_window_hides_it_only_while_the_agent_runs_here()
    {
        Pair();
        var host = Host(new AgentDesktopTests.FakeServer { Jobs = 0 });
        var (window, _) = Open(host);
        await host.StartAsync();
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Close();
        Assert.False(closed);
        Assert.False(window.IsVisible);
        window.Show();
        await host.StopAsync();
        window.Close();
        Assert.True(closed);
    }

    [AvaloniaFact]
    public async Task Log_stays_at_its_end_unless_scrolled_up()
    {
        Pair();
        var log = Path.Combine(Directory.CreateDirectory(Path.Combine(_dir, "logs")).FullName, $"agent-{DateTime.Now:yyyy-MM-dd}.log");
        void Write(string text) => File.AppendAllLines(log, Enumerable.Range(1, 60).Select(i => $"2026-12-22 10:00:00 {text} {i}"));
        Write("first");
        var (window, shell) = Open();
        await shell.RefreshAsync();
        Assert.True(Shows<MainView>(window));
        var scroll = window.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "LogScroll");
        bool AtEnd()
        {
            for (var i = 0; i < 3; i++) window.CaptureRenderedFrame(); // lays out, then draws
            return scroll.Offset.Y > 0 && scroll.Offset.Y + scroll.Viewport.Height >= scroll.Extent.Height - 1;
        }
        Assert.True(AtEnd());
        Write("second");
        await shell.RefreshAsync();
        Assert.True(AtEnd());

        scroll.Offset = new Vector(0, 100); // reading something older
        AtEnd();
        Write("third");
        await shell.RefreshAsync();
        Assert.False(AtEnd());
        Assert.Equal(100, scroll.Offset.Y);
        window.Close();
    }

    [AvaloniaFact]
    public void Window_fits_on_a_low_screen()
    {
        var (window, _) = Open();
        window.FitInto(new PixelRect(0, 0, 1366, 720), 1);
        Assert.Equal(680, window.Height);
        window.FitInto(new PixelRect(0, 30, 1920, 1010), 2); // a small screen with 200 % scaling
        Assert.Equal(465, window.Height);
        Assert.Equal(30, window.Position.Y);
        window.Close();
    }

    /// <summary>
    /// Draws every state, checks the colour of the dot, and keeps the pictures where CTRACK_SCREENSHOTS says (CI uploads
    /// them): look at them when changing the app.
    /// </summary>
    [AvaloniaFact]
    public async Task Every_state_is_drawn()
    {
        var (window, shell) = Open();
        await shell.RefreshAsync();
        Save(window, "1-pairing");
        shell.Pairing.ServerUrl = "https://budget.example.com";
        shell.Pairing.Code = "ABCD-2345";
        shell.Pairing.Error = "The pairing code is invalid or has expired.";
        Save(window, "2-pairing-error");

        Pair();
        var logs = Directory.CreateDirectory(Path.Combine(_dir, "logs")).FullName;
        File.WriteAllLines(Path.Combine(logs, $"agent-{DateTime.Now:yyyy-MM-dd}.log"), Enumerable.Range(0, 20).SelectMany(i => new[]
        {
            $"2026-12-22 14:{i:00}:05 14:{i:00}:05 read scan 5f0c2b1e-0000-4000-8000-0000000000{i:00}: {i % 7 + 3} lines ({60 + i}s)",
        }).Prepend("2026-12-22 13:58:40 13:58:40 connected to https://budget.example.com").Prepend("2026-12-22 13:57:52 Local model is ready."));

        AgentStatusFile.Write(_dir, Status(state: "reading"));
        _services.State = ServiceState.Running;
        shell.Main.AskServiceNow();
        await CheckAsync("3-green-reading", 0x007a47);

        AgentStatusFile.Write(_dir, Status("offline") with { NextRetryAt = DateTime.UtcNow.AddMinutes(4), LastError = "The local model or the server could not be reached" });
        await CheckAsync("4-amber-reconnecting", 0xc77700);

        _services.State = ServiceState.NotInstalled;
        AgentStatusFile.Write(_dir, Status(state: AgentStatusFile.Stopped, runMode: "app") with { LastError = AgentRunner.TokenRefused });
        shell.Main.AskServiceNow();
        await CheckAsync("5-red-refused", 0xb3261e);

        AgentStatusFile.Write(_dir, Status(state: AgentStatusFile.Stopped, runMode: "app"));
        await CheckAsync("6-grey-stopped", 0x6b7570);

        await shell.Main.Unpair.RunAsync();
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        await CheckAsync("7-smallest-unpairing", 0x6b7570);
        window.Close();

        async Task CheckAsync(string name, int colour)
        {
            await shell.RefreshAsync();
            var frame = Save(window, name);
            var dot = window.GetVisualDescendants().OfType<Ellipse>().Single(e => e.Name == "Dot");
            var middle = dot.TranslatePoint(new Point(dot.Bounds.Width / 2, dot.Bounds.Height / 2), window)!.Value;
            Assert.Equal(colour, Pixel(frame, middle));
        }
    }

    private static WriteableBitmap Save(Window window, string name)
    {
        Dispatcher.UIThread.RunJobs();
        for (var i = 0; i < 2; i++) window.CaptureRenderedFrame(); // the log scrolls to its end after the first layout
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("CTRACK_SCREENSHOTS") is { Length: > 0 } folder)
            frame.Save(Path.Combine(Directory.CreateDirectory(folder).FullName, name + ".png"));
        return frame;
    }

    private static int Pixel(WriteableBitmap frame, Point at)
    {
        using var buffer = frame.Lock();
        var offset = (int)at.Y * buffer.RowBytes + (int)at.X * 4;
        var bytes = new byte[4];
        System.Runtime.InteropServices.Marshal.Copy(buffer.Address + offset, bytes, 0, 4);
        return buffer.Format == PixelFormat.Rgba8888 ? bytes[0] << 16 | bytes[1] << 8 | bytes[2] : bytes[2] << 16 | bytes[1] << 8 | bytes[0];
    }

    private sealed class FakeServices : IServiceManager
    {
        public ServiceState State { get; set; } = ServiceState.NotInstalled;
        public ServiceState Query() => State;
        public string? Folder { get; set; }
        public string? InstalledIn() => Folder;
        public IReadOnlyList<ServiceCommand> InstallCommands(string agentExe, string agentDir) => [];
        public IReadOnlyList<ServiceCommand> UninstallCommands() => [];
        public ServiceCommand Start() => new("true", []);
        public ServiceCommand Stop() => new("true", []);
        public bool NeedsElevation => true;
    }
}
