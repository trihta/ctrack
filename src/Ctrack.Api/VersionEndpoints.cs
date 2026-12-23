using Ctrack.Versions;

namespace Ctrack.Api;

/// <summary>Which build this server is, and whether the programs on people's computers fit it (docs/versions.md).</summary>
public static class VersionEndpoints
{
    public static void MapVersionEndpoints(this WebApplication app) =>
        // Only for people who are signed in: a stranger needn't know how old the server is, so /health doesn't say it.
        app.MapGet("/api/version", () => Results.Ok(new { build = Build.Name(Build.Text), date = Build.Date })).RequireAuthorization();

    /// <summary>
    /// The answer to a program that is too old, or null when it may go on. Asked only where work is handed out, never where a result
    /// comes in: what was already done must not get lost.
    /// </summary>
    public static IResult? TooOld(HttpContext ctx, Compatibility rules, string agent) =>
        rules.Agents[agent].Judge(Version(ctx), null) != Fit.UpdateNeeded ? null
            : Results.Json(new { error = "too_old", message = rules.TooOld(agent) }, statusCode: StatusCodes.Status426UpgradeRequired);

    /// <summary>Tells a paired program which build it talks to.</summary>
    public static void SayBuild(HttpContext ctx) => ctx.Response.Headers[Compatibility.ServerHeader] = Build.Text;

    private static string? Version(HttpContext ctx) => ctx.Request.Headers["X-Agent-Version"].ToString() is { Length: > 0 and <= 40 } v ? v : null;

    /// <summary>Adds to each row with a "version" what its owner is shown about it.</summary>
    public static List<Dictionary<string, object?>> WithFit(this List<Dictionary<string, object?>> rows, Compatibility rules, string agent)
    {
        var newest = Build.NewestPublished(agent);
        foreach (var row in rows)
        {
            if (row["version"] is not string version) { row["fit"] = null; continue; } // it never reported
            row["fit"] = new
            {
                build = Build.Name(version),
                state = rules.Agents[agent].Judge(version, newest) switch { Fit.UpToDate => "ok", Fit.UpdateAvailable => "available", Fit.UpdateNeeded => "needed", _ => "unknown" },
                hint = rules.Hint(agent, version, newest),
                link = rules.Releases,
            };
        }
        return rows;
    }
}
