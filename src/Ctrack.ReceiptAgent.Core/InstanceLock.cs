namespace Ctrack.ReceiptAgent;

/// <summary>
/// One running agent per agent folder: holds agent.lock open exclusively until disposed (or the process ends).
/// The file stays afterwards: deleting and re-making it would drop the Windows service's permission on it.
/// </summary>
public sealed class InstanceLock : IDisposable
{
    public const string FileName = "agent.lock";
    private readonly FileStream? _file;

    private InstanceLock(FileStream? file) => _file = file;

    /// <summary>Null when another agent holds the lock. A lock file that is merely left over never counts.</summary>
    public static InstanceLock? TryAcquire(string agentDir)
    {
        var path = Path.Combine(agentDir, FileName);
        try
        {
            try
            {
                return new InstanceLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException && !IsHeld((IOException)ex))
            {
                // Not writable: a read-only disk, or another user's file. Locking it for reading still tells whether
                // somebody holds it, and holds it for us.
                return new InstanceLock(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, bufferSize: 1));
            }
        }
        catch (IOException ex) when (IsHeld(ex)) { return null; }
        // No lock file can be opened or made here at all: that must not stop the agent.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new InstanceLock(null); }
    }

    /// <summary>Somebody else has the file open exclusively (as opposed to: no permission, read-only, missing).</summary>
    private static bool IsHeld(IOException ex) => OperatingSystem.IsWindows()
        ? ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021) // sharing or lock violation
        : ex.HResult == (OperatingSystem.IsMacOS() ? 35 : 11); // EWOULDBLOCK from flock

    public void Dispose() => _file?.Dispose();
}
