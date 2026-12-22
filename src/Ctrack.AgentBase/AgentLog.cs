namespace Ctrack.ReceiptAgent;

/// <summary>
/// Writes agent messages to the console and to a daily log file in the agent's logs folder
/// (agent-YYYY-MM-DD.log), keeping the newest <see cref="KeepDays"/> files. File lines get a full timestamp.
/// Messages never contain receipt contents (the agent may read other community members' receipts).
/// </summary>
public sealed class AgentLog : TextWriter
{
    public const int KeepDays = 14;
    private readonly TextWriter _console;
    private readonly string _directory;
    private readonly Func<DateTime> _now;
    private readonly object _gate = new();
    private StreamWriter? _file;
    private DateOnly _fileDay;
    private readonly System.Text.StringBuilder _partial = new();

    public AgentLog(TextWriter console, string directory, Func<DateTime>? now = null)
    {
        _console = console;
        _directory = directory;
        _now = now ?? (() => DateTime.Now);
        try { Directory.CreateDirectory(directory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* console only until it can be written */ }
    }

    public string LogDirectoryPath => _directory;
    public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

    // Text written without a newline is collected until the line is complete.
    public override void Write(char value)
    {
        if (value == '\n') { string line; lock (_gate) { line = _partial.ToString(); _partial.Clear(); } WriteLine(line); }
        else if (value != '\r') lock (_gate) _partial.Append(value);
    }

    public override void WriteLine(string? value)
    {
        lock (_gate)
        {
            _console.WriteLine(value);
            try
            {
                var now = _now();
                var day = DateOnly.FromDateTime(now);
                if (_file is null || day != _fileDay) Rotate(day);
                _file!.WriteLine($"{now:yyyy-MM-dd HH:mm:ss} {value}");
                _file.Flush();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                /* a full disk, a locked file or a folder without write permission must not stop the agent */
            }
        }
    }

    private void Rotate(DateOnly day)
    {
        _file?.Dispose();
        _file = null; // if the new file can't be opened, the next line tries again
        _fileDay = day;
        _file = new StreamWriter(new FileStream(Path.Combine(_directory, $"agent-{day:yyyy-MM-dd}.log"),
            FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = false };
        foreach (var old in Directory.GetFiles(_directory, "agent-*.log").OrderDescending().Skip(KeepDays))
            try { File.Delete(old); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) lock (_gate) { _file?.Dispose(); _file = null; }
        base.Dispose(disposing);
    }
}
