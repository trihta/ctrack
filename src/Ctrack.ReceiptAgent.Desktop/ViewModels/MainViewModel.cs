using System.Collections.ObjectModel;
using System.Text.Json;
using Ctrack.Versions;

namespace Ctrack.ReceiptAgent.Desktop;

public enum Indicator { Green, Amber, Red, Grey }

/// <summary>
/// The agent of this folder, whoever runs it: this program, the background service or a terminal. Everything shown comes
/// from status.json, the log and the state of the service, read again by <see cref="RefreshAsync"/>.
/// </summary>
public sealed class MainViewModel : Observable
{
    private const int LogLinesShown = 500;
    private static readonly TimeSpan ServiceRefresh = TimeSpan.FromSeconds(10);

    private readonly string _configPath;
    private readonly AgentHost _host;
    private readonly IServiceManager _services;
    private readonly Func<string, Task<string?>> _serviceCommand;
    private readonly SemaphoreSlim _refreshing = new(1);
    private readonly LogTail _log = new();
    private DateTime _serviceAsked = DateTime.MinValue;
    private bool _paired, _live, _busy, _askingToUnpair, _statusMissed;
    /// <summary>The operating system has said once how the service is. Until then <see cref="Service"/> means nothing.</summary>
    private bool _serviceKnown;
    private Indicator _indicator = Indicator.Grey;
    private AgentStatus? _status;
    private ServiceState _service = ServiceState.Unknown;
    private string _indicatorText = "", _stateText = "", _runMode = "", _serverUrl = "", _settings = "", _logDirectory = "";
    private string _read = "–", _failed = "–", _lastTime = "–";
    private string? _problem, _message, _token, _serviceElsewhere;

    /// <param name="serviceCommand">Runs <c>ctrack-agent service …</c>; null when it worked, or what to tell the person.</param>
    public MainViewModel(string configPath, AgentHost host, IServiceManager services, Func<string, Task<string?>> serviceCommand)
    {
        (_configPath, _host, _services, _serviceCommand) = (configPath, host, services, serviceCommand);
        var folder = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
        FolderWarning = FolderProblem(folder) ?? ServiceFolder.Risk(folder);
        Start = new Command(() => DoAsync(StartAgentAsync), () => !Busy && ServiceIsOurs && _paired && !Running);
        Stop = new Command(() => DoAsync(StopAgentAsync), () => !Busy && (_host.IsRunning || ServiceRuns));
        InstallService = new Command(() => DoAsync(InstallAsync), () => !Busy && Service == ServiceState.NotInstalled);
        RemoveService = new Command(() => DoAsync(RemoveAsync), () => !Busy && _serviceKnown && Service != ServiceState.NotInstalled);
        OpenLogFolder = new Command(() => { Message = Links.OpenFolder(_logDirectory); return Task.CompletedTask; });
        Unpair = new Command(() => { AskingToUnpair = true; return Task.CompletedTask; }, () => !Busy);
        KeepPairing = new Command(() => { AskingToUnpair = false; return Task.CompletedTask; });
        ConfirmUnpair = new Command(() => DoAsync(UnpairAsync), () => !Busy);
    }

    /// <summary>Called after unpairing, with the address of the server.</summary>
    public Func<string, Task> Unpaired { get; set; } = _ => Task.CompletedTask;

    public Command Start { get; }
    public Command Stop { get; }
    public Command InstallService { get; }
    public Command RemoveService { get; }
    public Command OpenLogFolder { get; }
    /// <summary>Asks first; <see cref="ConfirmUnpair"/> does it.</summary>
    public Command Unpair { get; }
    public Command ConfirmUnpair { get; }
    public Command KeepPairing { get; }

    public Indicator Indicator { get => _indicator; private set => Set(ref _indicator, value); }
    public string IndicatorText { get => _indicatorText; private set => Set(ref _indicatorText, value); }
    public string StateText { get => _stateText; private set => Set(ref _stateText, value); }
    public AgentStatus? Status { get => _status; private set => Set(ref _status, value); }
    /// <summary>Who runs the agent.</summary>
    public string RunMode { get => _runMode; private set => Set(ref _runMode, value); }
    public ServiceState Service { get => _service; private set => Set(ref _service, value); }
    public string ServerUrl { get => _serverUrl; private set => Set(ref _serverUrl, value); }
    public string Read { get => _read; private set => Set(ref _read, value); }
    public string Failed { get => _failed; private set => Set(ref _failed, value); }
    public string LastTime { get => _lastTime; private set => Set(ref _lastTime, value); }
    public string Settings { get => _settings; private set => Set(ref _settings, value); }
    /// <summary>Why the agent stopped, or its last error.</summary>
    public string? Problem { get => _problem; private set => Set(ref _problem, value); }
    /// <summary>What came of the last button.</summary>
    public string? Message { get => _message; private set => Set(ref _message, value); }
    public string? FolderWarning { get; }
    /// <summary>Which build this is, small, at the bottom.</summary>
    public string About { get; } = $"Talerino Agent - OCR, {Build.Name(Build.Text)}";
    /// <summary>The installed service runs from another folder: neither it nor its state is this folder's.</summary>
    public string? ServiceElsewhere { get => _serviceElsewhere; private set => Set(ref _serviceElsewhere, value); }
    public bool AskingToUnpair { get => _askingToUnpair; private set => Set(ref _askingToUnpair, value); }
    public bool Busy { get => _busy; private set { if (Set(ref _busy, value)) RefreshCommands(); } }
    public ObservableCollection<string> LogLines { get; } = [];

    /// <summary>Known, and not the service of another folder.</summary>
    private bool ServiceIsOurs => _serviceKnown && ServiceElsewhere is null;
    /// <summary>Also while it starts, stops or waits to be restarted (Unknown): everything but NotInstalled is the service's.</summary>
    private bool ServiceRuns => ServiceIsOurs
        && (Service is ServiceState.Running or ServiceState.Unknown || _live && Status?.RunMode == "service");
    private bool Running => _live || _host.IsRunning || ServiceIsOurs && Service == ServiceState.Running;

    /// <summary>The next refresh asks the operating system again.</summary>
    public void AskServiceNow() => _serviceAsked = DateTime.MinValue;

    /// <summary>Reads everything on a background thread, then shows it on the caller's.</summary>
    public async Task RefreshAsync(AgentConfig? config = null)
    {
        await _refreshing.WaitAsync();
        try
        {
            try { config ??= AgentConfig.Load(_configPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return; }
            var directory = config.BaseDirectory;
            _logDirectory = config.Resolve(config.LogDirectory);
            var askService = DateTime.UtcNow - _serviceAsked >= ServiceRefresh || Service == ServiceState.Unknown;
            var (status, live, service, log) = await Task.Run(() =>
            {
                var found = AgentStatusFile.Read(directory);
                return (found, found is not null && AgentStatusFile.IsLive(found, DateTime.UtcNow, Processes.IsAlive),
                    askService ? (_services.Query(), _services.InstalledIn()) : ((ServiceState, string?)?)null, _log.Read(_logDirectory));
            });
            if (service is var (state, installedIn))
            {
                (Service, _serviceAsked, _serviceKnown) = (state, DateTime.UtcNow, true);
                ServiceElsewhere = state == ServiceState.NotInstalled ? null : ServiceFolder.Elsewhere(installedIn, directory);
            }
            if (_token is not null && _token != config.Token) _host.ForgetError(); // unpaired or paired again, here or in a terminal
            _token = config.Token;
            _paired = config.ServerUrl.Length > 0 && config.Token.Length > 0;
            ServerUrl = config.ServerUrl;
            // Read while it was being written: what was shown stays, once.
            if (status is null && !_statusMissed && Status is not null && File.Exists(Path.Combine(directory, AgentStatusFile.FileName)))
            {
                (_statusMissed, status) = (true, Status);
                live = AgentStatusFile.IsLive(status, DateTime.UtcNow, Processes.IsAlive);
            }
            else _statusMissed = false;
            // A run in this program that ended knows better than the file: that may still be from a run before it.
            _live = live && !(status!.ProcessId == Environment.ProcessId && status.RunMode == "app" && !_host.IsRunning);
            Show(status);
            Show(log.Restart, log.Lines);
            RefreshCommands();
        }
        finally { _refreshing.Release(); }
    }

    private void Show(AgentStatus? status)
    {
        Status = status;
        (Indicator, IndicatorText) = Judge(status);
        StateText = !_live ? _host.IsRunning ? "Starting the agent" : "The agent is not running. New receipts wait in Talerino."
            : status!.State switch
            {
                AgentRunner.NoModel => "Receipts wait in Talerino until the local model runs again",
                AgentRunner.WrongBuild => "Receipts wait in Talerino until this is solved. The agent keeps trying.",
                "starting" => "Loading the local model, this takes about a minute",
                "reading" => "Reading a receipt",
                "paused" => "Paused in Talerino",
                _ when status.Connection != "connected" => "The server cannot be reached. The agent keeps trying.",
                _ => "Waiting for receipts",
            };
        RunMode = _live ? status!.RunMode switch
            {
                "service" => "Background service",
                "app" when _host.IsRunning => "Running while I'm signed in",
                "app" => "Running in another window of this program",
                _ => "Running in a terminal (stop it there with Ctrl+C)",
            }
            : _host.IsRunning ? "Running while I'm signed in"
            : !ServiceIsOurs && _serviceKnown ? "Stopped"
            : Service == ServiceState.Running ? "Background service"
            : Service == ServiceState.Unknown ? "Background service, changing state"
            : "Stopped";
        Problem = _live ? status!.LastError is { } last ? status.State == AgentRunner.WrongBuild ? last : $"Last error: {last}" : null
            : _host.IsRunning ? null
            : _host.Error ?? (status?.State != AgentStatusFile.Stopped ? null // it was killed: its last error is not why
                : status.LastError == AgentRunner.TokenRefused ? AgentHost.RefusedHelp : status.LastError);
        Read = _live ? $"{status!.Read}" : "–";
        Failed = _live ? $"{status!.Failed}" : "–";
        LastTime = _live && status!.LastSeconds is { } seconds ? $"{seconds:0} s" : "–";
        Settings = _live
            ? $"{status!.Model}\nAsks every {status.PollSeconds} s · {(status.Threads is > 0 and var n ? $"{n} threads" : "threads automatic")} · context {status.ContextSize}"
            : "";
    }

    private (Indicator, string) Judge(AgentStatus? status)
    {
        if (!_paired) return (Indicator.Red, "Not paired");
        if (_live)
            return status!.Connection switch
            {
                "connected" when status.State == AgentRunner.NoModel => (Indicator.Amber, status.NextRetryAt is { } again
                    ? $"The model is not running, next try at {again.ToLocalTime():HH:mm}" : "The model is not running"),
                _ when status.State == AgentRunner.WrongBuild => (Indicator.Amber, "Update needed"),
                "connected" when status.State == "starting" => (Indicator.Amber, "Starting"),
                "connected" => (Indicator.Green, "Connected"),
                _ when status.NextRetryAt is { } next => (Indicator.Amber, $"Reconnecting, next try at {next.ToLocalTime():HH:mm}"),
                "offline" => (Indicator.Amber, "Reconnecting"),
                _ => (Indicator.Amber, "Connecting"),
            };
        if (_host.IsRunning) return (Indicator.Amber, "Starting");
        return status?.LastError == AgentRunner.TokenRefused ? (Indicator.Red, "Refused by the server") : (Indicator.Grey, "Stopped");
    }

    private void Show(bool restart, IReadOnlyList<string> lines)
    {
        if (restart) LogLines.Clear();
        foreach (var line in lines.TakeLast(LogLinesShown)) LogLines.Add(line);
        while (LogLines.Count > LogLinesShown) LogLines.RemoveAt(0);
    }

    private void RefreshCommands()
    {
        foreach (var command in new[] { Start, Stop, InstallService, RemoveService, Unpair, ConfirmUnpair }) command.Refresh();
    }

    // ---------- actions ----------

    private async Task DoAsync(Func<Task> action)
    {
        if (Busy) return;
        Busy = true;
        Message = null;
        try { await action(); }
        catch (Exception ex) { Message = ex is IOException or UnauthorizedAccessException ? ex.Message : $"That did not work ({ex.GetType().Name})."; }
        finally { Busy = false; }
        await RefreshAsync();
    }

    private async Task StartAgentAsync()
    {
        if (!ServiceIsOurs) return; // the service or this program? The next refresh tells
        Message = Service != ServiceState.NotInstalled ? await ServiceAsync("start") : await _host.StartAsync();
    }

    private async Task StopAgentAsync()
    {
        if (_host.IsRunning) await _host.StopAsync();
        else if (ServiceIsOurs) Message = await ServiceAsync("stop");
    }

    private async Task InstallAsync()
    {
        var ranHere = _host.IsRunning;
        if (ranHere) await _host.StopAsync(); // the service needs the folder for itself
        if (await ServiceAsync("install") is { } error)
        {
            if (ranHere) await _host.StartAsync();
            Message = error;
            return;
        }
        await RefreshAsync();
        Message = Service == ServiceState.Running
            ? "The background service is installed and running."
            : "The background service is installed and starts with the computer. Press Start to start it now.";
    }

    private async Task RemoveAsync() => Message = await ServiceAsync("uninstall") ?? "The background service is removed.";

    private async Task<string?> ServiceAsync(string action)
    {
        var error = await _serviceCommand(action);
        AskServiceNow();
        return error;
    }

    private async Task UnpairAsync()
    {
        AskingToUnpair = false;
        if (Running && !_host.IsRunning)
        {
            Message = "Stop the agent first: it still works with this pairing.";
            return;
        }
        await _host.StopAsync();
        var config = AgentConfig.Load(_configPath);
        using var held = SettingsChange.Begin(config, out var problem);
        if (held is null) { Message = problem; return; }
        config.Token = "";
        config.Save();
        await Unpaired(config.ServerUrl);
    }

    /// <summary>The service keeps running from this folder, so it should be a lasting one. Null when nothing is wrong.</summary>
    public static string? FolderProblem(string folder) =>
        folder.Split('/', '\\').Any(part => part.Equals("Downloads", StringComparison.OrdinalIgnoreCase))
            ? "The agent is in the Downloads folder. Move it to a folder of its own before you install the background service."
            : null;
}
