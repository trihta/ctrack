using Avalonia;
using Avalonia.Controls;

namespace Ctrack.ReceiptAgent.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (PdfWorker.Run(args) is { } pdfExitCode) return pdfExitCode; // this start only opens a PDF
        using var single = SingleWindow.TryTake(AppContext.BaseDirectory);
        if (single is null) return 0; // the window that is open comes forward
        return AppBuilder.Configure(() => new App { Single = single }).UsePlatformDetect()
            .StartWithClassicDesktopLifetime(args, ShutdownMode.OnMainWindowClose);
    }
}
