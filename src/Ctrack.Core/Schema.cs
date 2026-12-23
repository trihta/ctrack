namespace Ctrack.Core;

/// <summary>The migrations this server was built with. The files are part of this assembly, for their names only; the migrator runs them.</summary>
public static class Schema
{
    private const string Prefix = "migrations/";

    public static readonly string Newest = typeof(Schema).Assembly.GetManifestResourceNames()
        .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)).Select(n => n[Prefix.Length..]).Max(StringComparer.Ordinal)!;
}
