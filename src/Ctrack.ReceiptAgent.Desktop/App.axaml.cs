using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Ctrack.ReceiptAgent.Desktop;

/// <summary>Puts the parts together: the window, the tray icon and the agent this program may run.</summary>
public sealed partial class App : Application
{
    private PosixSignalRegistration[] _signals = []; // they end with their registration

    /// <summary>Tells when the program was started a second time.</summary>
    internal SingleWindow? Single { get; init; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) Start(desktop);
        base.OnFrameworkInitializationCompleted();
    }

    private void Start(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var host = new AgentHost(AgentConfig.DefaultPath);
        var main = new MainViewModel(AgentConfig.DefaultPath, host, ServiceManager.ForCurrentOs(Environment.UserName), ServiceControl.RunAsync);
        var shell = new ShellViewModel(AgentConfig.DefaultPath, new PairingViewModel(AgentConfig.DefaultPath), main);
        var window = new MainWindow { DataContext = shell, KeepsRunning = () => host.IsRunning };
        desktop.MainWindow = window;
        AddTray(desktop, window, main, host);

        // The local model is a program of its own and must not stay behind when this one ends. If this one is killed, Windows
        // ends the model too; Linux doesn't (see EndWithParent).
        void StopAgent() => Task.Run(host.StopAsync).Wait(TimeSpan.FromSeconds(10));
        desktop.ShutdownRequested += (_, _) => StopAgent(); // signing out
        desktop.Exit += (_, _) => StopAgent();
        // `kill`, Ctrl+C or a closed terminal: without this .NET just ends the program.
        if (!OperatingSystem.IsWindows())
            _signals = [.. new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP }.Select(s => PosixSignalRegistration.Create(s, signal =>
            {
                signal.Cancel = true;
                Dispatcher.UIThread.Post(() => desktop.Shutdown());
            }))];

        var refresh = Task.CompletedTask;
        void Refresh(object? sender, EventArgs e)
        {
            if (Single?.WasAsked() == true) window.Reopen();
            if (refresh.IsCompleted) refresh = shell.RefreshAsync(); // not another one while the system is slow to answer
        }
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += Refresh;
        timer.Start();
        Refresh(null, EventArgs.Empty);
        _ = Task.Run(Tray.IsShown).ContinueWith(shown => window.CanHide = shown.Result, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void AddTray(IClassicDesktopStyleApplicationLifetime desktop, MainWindow window, MainViewModel main, AgentHost host)
    {
        var icons = Enum.GetValues<Indicator>().ToDictionary(i => i,
            i => new WindowIcon(AssetLoader.Open(new Uri($"avares://ctrack-agent-gui/Assets/tray-{i.ToString().ToLowerInvariant()}.png"))));
        var open = new NativeMenuItem("Open Talerino receipt agent");
        var toggle = new NativeMenuItem("Start");
        var quit = new NativeMenuItem("Quit");
        var tray = new TrayIcon { Menu = new NativeMenu { open, toggle, new NativeMenuItemSeparator(), quit } };
        open.Click += (_, _) => window.Reopen();
        tray.Clicked += (_, _) => window.Reopen();
        toggle.Click += async (_, _) => await (main.Stop.CanExecute(null) ? main.Stop : main.Start).RunAsync();
        quit.Click += (_, _) => desktop.Shutdown();

        void Show()
        {
            tray.Icon = icons[main.Indicator];
            tray.ToolTipText = $"Talerino receipt agent: {main.IndicatorText}";
            var stops = main.Stop.CanExecute(null);
            toggle.Header = stops ? "Stop" : "Start";
            toggle.IsEnabled = stops || main.Start.CanExecute(null);
            quit.Header = host.IsRunning ? "Quit and stop the agent" : "Quit";
        }

        Show();
        main.PropertyChanged += (_, _) => Show();
        main.Start.CanExecuteChanged += (_, _) => Show();
        TrayIcon.SetIcons(this, [tray]);
    }
}
