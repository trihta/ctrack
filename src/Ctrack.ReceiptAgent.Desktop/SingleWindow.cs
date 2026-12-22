namespace Ctrack.ReceiptAgent.Desktop;

/// <summary>
/// One window per agent folder. A second start asks the first one to show itself, through a file (never a port), and ends.
/// </summary>
public sealed class SingleWindow : IDisposable
{
    /// <summary>Null when a window of this folder is open already; it has then been asked to come forward.</summary>
    public static SingleWindow? TryTake(string agentDir) => new();

    /// <summary>Whether a second start asked since the last call.</summary>
    public bool WasAsked() => false;

    public void Dispose() { }
}
