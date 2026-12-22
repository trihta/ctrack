using Avalonia;
using Avalonia.Controls;

namespace Ctrack.ReceiptAgent.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args) => PdfWorker.Run(args) ?? AppBuilder.Configure<App>().UsePlatformDetect()
        .StartWithClassicDesktopLifetime(args, ShutdownMode.OnMainWindowClose);
}
