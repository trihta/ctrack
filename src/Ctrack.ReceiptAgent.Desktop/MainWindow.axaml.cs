using Avalonia.Controls;

namespace Ctrack.ReceiptAgent.Desktop;

public sealed partial class MainWindow : Window
{
    public MainWindow() => InitializeComponent();

    /// <summary>While this is so, closing the window doesn't end the program (and the agent in it).</summary>
    public Func<bool> KeepsRunning { get; init; } = () => false;
    /// <summary>There is a tray icon to bring a hidden window back; otherwise it is minimized.</summary>
    public bool CanHide { get; set; } = true;

    public void Reopen()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // Not when the program quits or the person signs out.
        if (e.CloseReason == WindowCloseReason.WindowClosing && KeepsRunning())
        {
            e.Cancel = true;
            if (CanHide) Hide();
            else WindowState = WindowState.Minimized;
        }
        base.OnClosing(e);
    }
}
