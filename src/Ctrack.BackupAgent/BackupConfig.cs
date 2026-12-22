using System.Text.Json;

namespace Ctrack.BackupAgent;

/// <summary>backup.json next to the program: the server, this computer's secret token, and the mark on its copies.</summary>
public sealed class BackupConfig
{
    public const string FileName = "backup.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string ServerUrl { get; set; } = "";
    public string Token { get; set; } = "";
    /// <summary>In the names of this program's copies: two programs can share a folder and each deletes only its own. New with every
    /// pairing: copies of another account, or of the server, are not this pairing's to delete.</summary>
    public string Mark { get; set; } = "";
    /// <summary>Windows shares (\\nas\backup) confirmed on this computer. Opening one signs this computer in there, so the server can't name just any.</summary>
    public List<string> Shares { get; set; } = [];

    public bool Paired => ServerUrl.Length > 0 && Token.Length > 0;

    public static BackupConfig Load(string directory)
    {
        var path = Path.Combine(directory, FileName);
        var config = File.Exists(path) ? JsonSerializer.Deserialize<BackupConfig>(File.ReadAllText(path), Json) ?? new() : new();
        if (config.Mark.Length != 8 || !config.Mark.All(char.IsAsciiHexDigitLower)) config.Mark = NewMark();
        return config;
    }

    public static string NewMark() => Guid.NewGuid().ToString("N")[..8];

    /// <summary>What is wrong with a folder the server names, or null. Checked here, before anything is opened.</summary>
    public string? FolderProblem(string folder, bool? windows = null)
    {
        if (!(windows ?? OperatingSystem.IsWindows())) return folder.StartsWith('/') ? null : $"{folder} is not a folder of this computer.";
        var path = folder.Replace('/', '\\');
        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\') return null;
        if (!path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith(@"\\?", StringComparison.Ordinal) || path.StartsWith(@"\\.", StringComparison.Ordinal))
            return $"{folder} is not a folder of this computer.";
        return Shares.Any(s => (path + '\\').StartsWith(s.TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase)) && !path.Split('\\').Contains("..") ? null
            : $"{folder} is on another computer. Confirm it here once: ctrack-backup allow-share {folder}";
    }

    /// <summary>A new file takes the place of the old one, so that a crash can't leave half of it. Only its owner may read it on Linux.</summary>
    public void Save(string directory)
    {
        var path = Path.Combine(directory, FileName);
        File.Delete(path + ".new");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var file = new FileStream(path + ".new", options))
        {
            JsonSerializer.Serialize(file, this, Json);
            file.Flush(flushToDisk: true);
        }
        File.Move(path + ".new", path, overwrite: true);
    }
}

/// <summary>state.json: what the program must remember over a restart. Written in place: as a Windows service it may not create files here.</summary>
/// <param name="Folder">Where the last good copy went.</param>
public sealed record BackupState(DateTime? LastGood = null, DateTimeOffset? HandledRequest = null, string? Folder = null)
{
    public const string FileName = "state.json";

    public static BackupState Load(string directory)
    {
        try { return JsonSerializer.Deserialize<BackupState>(File.ReadAllText(Path.Combine(directory, FileName))) ?? new(); }
        // Missing, empty or damaged: at worst one copy more than needed.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    public void Save(string directory)
    {
        try { File.WriteAllText(Path.Combine(directory, FileName), JsonSerializer.Serialize(this)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
