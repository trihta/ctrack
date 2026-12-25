using System.Text.Json;

namespace Ctrack.Versions;

public enum Fit { UpToDate, UpdateAvailable, UpdateNeeded, Unknown }

/// <summary>What compatibility.json says about one of the programs for people's computers.</summary>
/// <param name="OldestThatWorks">Older ones are refused by the server.</param>
/// <param name="Recommended">Older ones work, and their owner gets a hint.</param>
/// <param name="Why">What the recommended one does better, after "build 105 ...".</param>
/// <param name="NeedsServer">The oldest server this program can talk to; 0 also for servers from before the numbers.</param>
/// <param name="Before101">What was published before the numbers, oldest first. They count as 1, 2, 3 ...</param>
public sealed record AgentRule(string Name, string OldestThatWorks, string Recommended, string Why, int NeedsServer, string[] Before101)
{
    /// <summary>Where a build stands in the line, or null for a text nobody knows.</summary>
    public int? Count(string? version)
    {
        if (version == Build.Dev) return int.MaxValue;
        if (Build.Number(version) is { } n) return n >= Build.First ? n : null;
        var old = Array.IndexOf(Before101, version);
        return old < 0 ? null : old + 1;
    }

    /// <param name="newest">The newest published one, <see cref="Build.NewestPublished"/>. Nobody is told to get what isn't there.</param>
    public Fit Judge(string? version, int? newest) => Count(version) switch
    {
        null => Fit.Unknown, // never blocked for a text we don't know
        var n when n < Count(OldestThatWorks) => Fit.UpdateNeeded,
        var n when n < Count(Recommended) && (newest is null || Count(Recommended) < Build.First || newest >= Count(Recommended)) => Fit.UpdateAvailable,
        _ => Fit.UpToDate,
    };
}

public sealed record CopyRule(int Format);

/// <summary>compatibility.json: which builds work together. Part of the program; nothing is asked on the internet.</summary>
public sealed record Compatibility(string Releases, IReadOnlyDictionary<string, AgentRule> Agents, CopyRule Copies)
{
    public const string OcrAgent = "ocr-agent", BackupAgent = "backup-agent", BankAgent = "bank-agent";
    /// <summary>The server's build, in its answers to paired programs.</summary>
    public const string ServerHeader = "X-Ctrack-Build";

    public static readonly Compatibility Current = Load();

    public static Compatibility Parse(string json) => JsonSerializer.Deserialize<Compatibility>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))
        ?? throw new InvalidDataException("compatibility.json is empty");

    private static Compatibility Load()
    {
        using var reader = new StreamReader(typeof(Compatibility).Assembly.GetManifestResourceStream("compatibility.json")!);
        return Parse(reader.ReadToEnd());
    }

    /// <summary>What a program that is too old is told.</summary>
    public string TooOld(string agent) => $"This program is too old for the server. Install {Build.Name(Agents[agent].OldestThatWorks)} or later: {Releases}";

    /// <summary>What the owner of a program is told about it, or null when there is nothing to do.</summary>
    public string? Hint(string agent, string? version, int? newest)
    {
        var rule = Agents[agent];
        return rule.Judge(version, newest) switch
        {
            Fit.UpdateNeeded => $"This build is too old for the server and is inactive until it is updated. Install {Build.Name(rule.OldestThatWorks)} or later.",
            Fit.UpdateAvailable => $"The newer {Build.Name(newest >= Build.First ? $"{newest}" : rule.Recommended)} {rule.Why}.",
            _ => null,
        };
    }

    /// <summary>Why a program with this need can't work with that server, or null. A server that doesn't say its build is from before the numbers.</summary>
    public static string? ServerProblem(string? serverBuild, int needs) =>
        serverBuild == Build.Dev || (Build.Number(serverBuild) ?? 0) >= needs ? null
            : $"The server is older than this program needs (it is {(serverBuild is null ? "from before build 101" : Build.Name(serverBuild))}, and has to be build {needs} or newer). Ask the server administrator to update it.";
}

/// <summary>A program and a server that don't fit together. It goes on trying: one of the two will be updated.</summary>
public sealed class WrongBuildException(string message) : Exception(message)
{
    /// <summary>Throws when the server said that this program is too old, or is itself too old for it.</summary>
    /// <param name="paired">The server says its build only to paired programs.</param>
    public static async Task ThrowIfAsync(HttpResponseMessage response, string agent, bool paired = true, int? needs = null, CancellationToken ct = default)
    {
        if (response.StatusCode == System.Net.HttpStatusCode.UpgradeRequired) throw new WrongBuildException(await TextAsync(response, agent, ct));
        if (!paired || !response.IsSuccessStatusCode) return;
        var build = response.Headers.TryGetValues(Compatibility.ServerHeader, out var values) ? values.First() : null;
        if (Compatibility.ServerProblem(build, needs ?? Compatibility.Current.Agents[agent].NeedsServer) is { } problem) throw new WrongBuildException(problem);
    }

    private static async Task<string> TextAsync(HttpResponseMessage response, string agent, CancellationToken ct)
    {
        try
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            // One line of readable text: it goes into the log and the window.
            if (body.RootElement.GetProperty("message").GetString() is { Length: > 0 and <= 300 } text && !text.Any(char.IsControl)) return text;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException) { }
        return Compatibility.Current.TooOld(agent);
    }
}
