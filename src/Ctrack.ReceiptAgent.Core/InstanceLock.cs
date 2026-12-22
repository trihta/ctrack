namespace Ctrack.ReceiptAgent;

/// <summary>One running agent per agent folder: holds agent.lock open exclusively until disposed (or the process ends).</summary>
public sealed class InstanceLock : IDisposable
{
    public const string FileName = "agent.lock";
    private readonly FileStream? _file;

    private InstanceLock(FileStream? file) => _file = file;

    /// <summary>Null when another agent holds the lock.</summary>
    public static InstanceLock? TryAcquire(string agentDir)
    {
        var path = Path.Combine(agentDir, FileName);
        try
        {
            return new InstanceLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                bufferSize: 1, FileOptions.DeleteOnClose));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A lock file that exists and can't be opened is another agent's. None at all means the folder can't be
            // written to (permissions, read-only disk): nobody can hold a lock there, and that must not stop the agent.
            return File.Exists(path) ? null : new InstanceLock(null);
        }
    }

    public void Dispose() => _file?.Dispose();
}
