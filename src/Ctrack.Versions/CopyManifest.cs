using System.Text.Json;

namespace Ctrack.Versions;

/// <summary>
/// manifest.json in every backup: what is needed to put it back. Nothing about a person. In a user's copy it lies beside data.json, in
/// the server's it is one more part encrypted with age, because the backup program takes no other parts.
/// </summary>
/// <param name="Kind">"person" or "server".</param>
/// <param name="NewestMigration">The state of the database, like 0032_build_numbers.sql.</param>
public sealed record CopyManifest(int Format, string Kind, string ServerBuild, string? NewestMigration, DateTimeOffset MadeAt)
{
    public const string FileName = "manifest.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static CopyManifest Of(string kind, string? newestMigration) =>
        new(Compatibility.Current.Copies.Format, kind, Build.Text, newestMigration, DateTimeOffset.UtcNow);

    /// <summary>On one line.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>Throws a <see cref="JsonException"/> for anything else.</summary>
    public static CopyManifest Parse(string text) =>
        JsonSerializer.Deserialize<CopyManifest>(text, Json) is { Format: > 0 } m ? m : throw new JsonException("Not a Talerino manifest");

    /// <summary>Why this server can't take the copy, or null when it can.</summary>
    /// <param name="newestKnown">The newest migration this server has.</param>
    public string? Problem(string newestKnown, int format)
    {
        var get = Build.Number(ServerBuild) is not null ? $"It needs server build {ServerBuild} or newer." : "It needs a newer server.";
        if (Format > format) return $"This copy has a newer format ({Format}) than this server knows ({format}). {get}";
        if (NewestMigration is not null && string.CompareOrdinal(NewestMigration, newestKnown) > 0)
            return $"This copy's database is newer ({NewestMigration}) than this server knows ({newestKnown}). {get}";
        return null;
    }
}
