using System.Text;
using System.Text.RegularExpressions;

namespace Ctrack.ReceiptAgent.Desktop;

/// <summary>Follows today's log file: each <see cref="Read"/> gives the lines written since the one before.</summary>
public sealed partial class LogTail
{
    /// <summary>Of a long file only the end is read; far more than the lines shown.</summary>
    private const int FromEnd = 256 * 1024;
    private string? _path;
    private long _position;

    // The file puts date and time before each line, and most messages start with the time themselves.
    [GeneratedRegex(@"^\d{4}-\d\d-\d\d (\d\d:\d\d:\d\d) (?:\d\d:\d\d:\d\d )?")]
    private static partial Regex Times();

    /// <summary>New lines, and whether they start a new list (another day, or the file was replaced).</summary>
    public (bool Restart, IReadOnlyList<string> Lines) Read(string directory)
    {
        var path = Path.Combine(directory, $"agent-{DateTime.Now:yyyy-MM-dd}.log");
        var restart = path != _path;
        if (restart) (_path, _position) = (path, 0);
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length < _position) (restart, _position) = (true, 0);
            var cut = _position == 0 && file.Length > FromEnd;
            if (cut) _position = file.Length - FromEnd;
            file.Position = _position;
            var bytes = new byte[file.Length - _position];
            var read = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            var end = Array.LastIndexOf(bytes, (byte)'\n', Math.Max(0, read - 1), read) + 1; // a line still being written waits
            _position += end;
            var lines = Encoding.UTF8.GetString(bytes, 0, end).Split('\n')[..^1].Skip(cut ? 1 : 0)
                .Select(line => Times().Replace(line.TrimEnd('\r'), "$1 ")).ToList();
            return (restart, lines);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (restart, []); }
    }
}
