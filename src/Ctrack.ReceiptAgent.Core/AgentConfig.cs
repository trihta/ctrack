using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ctrack.ReceiptAgent;

public sealed class LlamaOptions
{
    /// <summary>llama-server, relative to the agent folder (".exe" is added on Windows).</summary>
    public string Executable { get; set; } = "llama/llama-server";
    public string Model { get; set; } = "model/Qwen3VL-2B-Instruct-Q4_K_M.gguf";
    public string Mmproj { get; set; } = "model/mmproj-Qwen3VL-2B-Instruct-Q8_0.gguf";
    public int Port { get; set; } = 8089;
    /// <summary>CPU threads for the model; 0 lets llama.cpp decide.</summary>
    public int Threads { get; set; }
    public int ContextSize { get; set; } = 8192;
    /// <summary>Extra llama-server arguments, e.g. ["-ngl", "99"] with a GPU build.</summary>
    public List<string> ExtraArgs { get; set; } = [];
    /// <summary>Use an already running OpenAI-compatible server instead of starting the bundled one.</summary>
    public string? ExternalUrl { get; set; }
}

/// <summary>agent.json, kept next to the agent. Holds the server address and the agent's secret token.</summary>
public sealed class AgentConfig
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public string ServerUrl { get; set; } = "";
    public string Token { get; set; } = "";
    public int PollSeconds { get; set; } = 10;
    public int MaxImageSide { get; set; } = 1280;
    /// <summary>Daily log files (14 kept), relative to the agent folder.</summary>
    public string LogDirectory { get; set; } = "logs";
    public LlamaOptions Llama { get; set; } = new();

    [JsonIgnore] public string Path { get; private set; } = "";
    [JsonIgnore] public string BaseDirectory => System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!;

    /// <summary>Without details: they could quote the file, which holds the token.</summary>
    public const string Unreadable = "The settings file agent.json cannot be read. Correct it, or delete it and pair this computer again.";

    public static string DefaultPath => System.IO.Path.Combine(AppContext.BaseDirectory, "agent.json");

    /// <summary>The defaults, for a file that can't be read.</summary>
    public static AgentConfig Defaults(string? path = null) => new() { Path = path ?? DefaultPath };

    public static AgentConfig Load(string? path = null)
    {
        path ??= DefaultPath;
        var config = File.Exists(path)
            ? JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(path), Json) ?? new AgentConfig()
            : new AgentConfig();
        config.Path = path;
        return config;
    }

    private string NewPath => Path + ".new";

    /// <summary>Writes a new file and puts it in the place of the old one, so that a crash can't leave half a file.</summary>
    public void Save()
    {
        using (var file = CreateNew())
        {
            JsonSerializer.Serialize(file, this, Json);
            file.Flush(flushToDisk: true);
        }
        for (var tries = 1; ; tries++)
        {
            try { File.Move(NewPath, Path, overwrite: true); return; }
            // Windows: another program (the app, looking every 2 seconds) has the old one open for a moment.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && OperatingSystem.IsWindows() && tries < 20) { Thread.Sleep(50); }
        }
    }

    /// <summary>Whether <see cref="Save"/> would work now.</summary>
    public bool CanSave()
    {
        try
        {
            CreateNew().Dispose();
            File.Delete(NewPath);
            if (File.Exists(Path)) new FileStream(Path, FileMode.Open, FileAccess.ReadWrite).Dispose();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private FileStream CreateNew()
    {
        File.Delete(NewPath);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        // The token is a secret: the file is readable by this user only where the OS supports it.
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(NewPath, options);
    }

    /// <summary>A path from the config, resolved against the agent folder.</summary>
    public string Resolve(string relative)
    {
        var full = System.IO.Path.IsPathRooted(relative) ? relative : System.IO.Path.Combine(BaseDirectory, relative);
        if (OperatingSystem.IsWindows() && !File.Exists(full) && File.Exists(full + ".exe")) return full + ".exe";
        return full;
    }
}
