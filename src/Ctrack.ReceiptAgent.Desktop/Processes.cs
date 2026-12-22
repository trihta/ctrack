using System.Diagnostics;

namespace Ctrack.ReceiptAgent.Desktop;

public static class Processes
{
    public static bool IsAlive(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id); // also for other users' processes (the service)
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
    }
}
