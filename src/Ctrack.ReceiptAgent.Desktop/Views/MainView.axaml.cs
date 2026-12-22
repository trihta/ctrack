using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Threading;

namespace Ctrack.ReceiptAgent.Desktop;

public sealed partial class MainView : UserControl
{
    /// <summary>The same colours as the tray icons.</summary>
    public static readonly IValueConverter IndicatorBrush = new FuncValueConverter<Indicator, IBrush>(indicator => new SolidColorBrush(indicator switch
    {
        Indicator.Green => Color.FromRgb(0x00, 0x7a, 0x47),
        Indicator.Amber => Color.FromRgb(0xc7, 0x77, 0x00),
        Indicator.Red => Color.FromRgb(0xb3, 0x26, 0x1e),
        _ => Color.FromRgb(0x6b, 0x75, 0x70),
    }));

    public static readonly IValueConverter IsNotInstalled = new FuncValueConverter<ServiceState, bool>(s => s == ServiceState.NotInstalled);
    public static readonly IValueConverter IsInstalled = new FuncValueConverter<ServiceState, bool>(s => s != ServiceState.NotInstalled);

    private bool _atEnd = true;

    public MainView()
    {
        InitializeComponent();
        // New lines keep the end in view, unless the person has scrolled up to read.
        LogScroll.ScrollChanged += (_, e) =>
        {
            if (e.ExtentDelta.Y == 0 && e.ViewportDelta.Y == 0)
                _atEnd = LogScroll.Offset.Y + LogScroll.Viewport.Height >= LogScroll.Extent.Height - 2;
            else if (_atEnd) Dispatcher.UIThread.Post(LogScroll.ScrollToEnd); // when the new size is settled
        };
    }
}
