using System.Text.Json;

namespace Ctrack.BackupAgent;

/// <summary>backup.json next to the program: the server, this computer's secret token, and the mark on its copies.</summary>
public sealed class BackupConfig
{
    public const string FileName = "backup.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string ServerUrl { get; set; } = "";
    public string Token { get; set; } = "";
    /// <summary>In the names of this program's copies: two programs can share a folder and each deletes only its own. Stays when it is paired again.</summary>
    public string Mark { get; set; } = "";

    public bool Paired => ServerUrl.Length > 0 && Token.Length > 0;

    public static BackupConfig Load(string directory)
    {
        var path = Path.Combine(directory, FileName);
        var config = File.Exists(path) ? JsonSerializer.Deserialize<BackupConfig>(File.ReadAllText(path), Json) ?? new() : new();
        if (config.Mark.Length != 8 || !config.Mark.All(char.IsAsciiHexDigitLower)) config.Mark = Guid.NewGuid().ToString("N")[..8];
        return config;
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
public sealed record BackupState(DateTime? LastGood = null, DateTimeOffset? HandledRequest = null)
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
