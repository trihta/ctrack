using System.Globalization;
using System.Reflection;

namespace Ctrack.Versions;

/// <summary>Which build this is. One line of numbers for everything that is published, from 101 (docs/versions.md).</summary>
public static class Build
{
    /// <summary>A build that wasn't published. It counts as the newest.</summary>
    public const string Dev = "dev";
    public const int First = 101;

    private static readonly Dictionary<string, string?> Facts = typeof(Build).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Where(a => a.Key.StartsWith("Ctrack", StringComparison.Ordinal)).ToDictionary(a => a.Key, a => a.Value);

    /// <summary>"105", or "dev".</summary>
    public static readonly string Text = Facts.GetValueOrDefault("CtrackBuild") is { Length: > 0 } text ? text : Dev;

    /// <summary>The day it was built, like 2026-12-23; null for a build that wasn't published.</summary>
    public static readonly string? Date = Facts.GetValueOrDefault("CtrackBuildDate");

    /// <summary>The newest agent that was published when this server was built: 0 for none with a number, null when unknown.</summary>
    public static int? NewestPublished(string agent) => Number(Facts.GetValueOrDefault("CtrackNewest." + agent));

    public static int? Number(string? text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    /// <summary>For people: "build 105", "version 0.3.0" from before the numbers, or "development build".</summary>
    public static string Name(string? text) => text is null ? "unknown build" : text == Dev ? "development build" : Number(text) is not null ? $"build {text}" : $"version {text}";
}
