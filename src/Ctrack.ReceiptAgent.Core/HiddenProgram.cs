using System.Diagnostics;

namespace Ctrack.ReceiptAgent;

/// <summary>
/// Every program the agent starts for itself is started with this. On Windows a console program started by a window or a
/// service gets a console of its own otherwise, which flashes up or, for the model, stays open and ends it when closed.
/// </summary>
public static class HiddenProgram
{
    public static ProcessStartInfo Info(string file, params IEnumerable<string> arguments) => new(file, arguments)
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
    };
}
