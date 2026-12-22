namespace Ctrack.ReceiptAgent.Desktop;

public static class Tray
{
    /// <summary>
    /// Whether the desktop shows tray icons. Plain GNOME doesn't: a window hidden there could not be brought back.
    /// </summary>
    public static bool IsShown() => !OperatingSystem.IsLinux()
        || ServiceManager.Run(new ServiceCommand("/usr/bin/busctl", ["--user", "status", "org.kde.StatusNotifierWatcher"])).ExitCode == 0;
}
