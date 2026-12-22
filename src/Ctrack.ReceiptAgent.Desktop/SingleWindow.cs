namespace Ctrack.ReceiptAgent.Desktop;

/// <summary>
/// One window per agent folder. A second start asks the first one to show itself, through a file (never a port), and ends.
/// </summary>
public sealed class SingleWindow : IDisposable
{
    public const string LockName = "app.lock", RequestName = "app.show";
    private readonly InstanceLock _held;
    private readonly string _request;

    private SingleWindow(InstanceLock held, string request) => (_held, _request) = (held, request);

    /// <summary>Null when a window of this folder is open already; it has then been asked to come forward.</summary>
    public static SingleWindow? TryTake(string agentDir)
    {
        var request = Path.Combine(agentDir, RequestName);
        if (InstanceLock.TryAcquire(agentDir, LockName) is { } held)
        {
            var window = new SingleWindow(held, request);
            window.WasAsked(); // a request left over from the window before
            return window;
        }
        try { File.WriteAllText(request, ""); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>Whether a second start asked since the last call.</summary>
    public bool WasAsked()
    {
        if (!File.Exists(_request)) return false;
        try { File.Delete(_request); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public void Dispose() => _held.Dispose();
}
