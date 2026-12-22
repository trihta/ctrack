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
    public int MaxImageSide { get; set; } = 2048;
    /// <summary>Daily log files (14 kept), relative to the agent folder.</summary>
    public string LogDirectory { get; set; } = "logs";
    public LlamaOptions Llama { get; set; } = new();

    [JsonIgnore] public string Path { get; private set; } = "";
    [JsonIgnore] public string BaseDirectory => System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!;

    public static string DefaultPath => System.IO.Path.Combine(AppContext.BaseDirectory, "agent.json");

    public static AgentConfig Load(string? path = null)
    {
        path ??= DefaultPath;
        var config = File.Exists(path)
            ? JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(path), Json) ?? new AgentConfig()
            : new AgentConfig();
        config.Path = path;
        return config;
    }

    public void Save()
    {
        File.WriteAllText(Path, JsonSerializer.Serialize(this, Json));
        // The token is a secret: keep the file readable by this user only where the OS supports it.
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>A path from the config, resolved against the agent folder.</summary>
    public string Resolve(string relative)
    {
        var full = System.IO.Path.IsPathRooted(relative) ? relative : System.IO.Path.Combine(BaseDirectory, relative);
        if (OperatingSystem.IsWindows() && !File.Exists(full) && File.Exists(full + ".exe")) return full + ".exe";
        return full;
    }
}
