using System.Text.RegularExpressions;
using Ctrack.Core;
using Microsoft.AspNetCore.Authentication;
using Npgsql;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <summary>
/// A server that shows Talerino to visitors (docs/demo.md). Each one gets an account of their own with made-up data, which is deleted after
/// Demo:Minutes. Off when that isn't set; the database refuses it where anybody else has an account.
/// </summary>
public static class Demo
{
    public static int? Minutes(IConfiguration config) => int.TryParse(config["Demo:Minutes"], out var m) && m is >= 5 and <= 1440 ? m : null;

    /// <summary>When a visitor's account goes; null for everybody else.</summary>
    public static async Task<DateTimeOffset?> EndsAsync(Db db, IConfiguration config, Guid user)
    {
        if (Minutes(config) is not { } minutes) return null;
        return await db.AsUserAsync(user, async (c, t) => await Cmd(c, t, "select app.demo_since()").ExecuteScalarAsync()) is DateTime since
            ? new DateTimeOffset(since, TimeSpan.Zero).AddMinutes(minutes) : null;
    }
}

/// <summary>The made-up household. It is written as its owner, through the same row-level security as anybody's input.</summary>
public static partial class SampleData
{
    [GeneratedRegex(@"\{\{(.*?)\|(.*?)\}\}")] private static partial Regex Words();

    /// <summary>The script in one language: {{English|Slovenian}} becomes one of the two.</summary>
    public static string In(string? language)
    {
        using var stream = typeof(SampleData).Assembly.GetManifestResourceStream("sample.sql")!;
        using var reader = new StreamReader(stream);
        return Words().Replace(reader.ReadToEnd(), language == "sl" ? "$2" : "$1");
    }

    public static Task FillAsync(NpgsqlConnection c, NpgsqlTransaction t, string? language) => Cmd(c, t, In(language)).ExecuteNonQueryAsync();
}

public sealed record DemoBody(string? Language);

public static class DemoEndpoints
{
    public const string StartPolicy = "demo-start";

    public static void MapDemoEndpoints(this WebApplication app)
    {
        app.MapPost("/auth/demo", async (DemoBody b, HttpContext ctx, NpgsqlDataSource data, Db db, Sessions sessions, IConfiguration config) =>
        {
            if (Demo.Minutes(config) is null) return Results.NotFound();
            if (await Sessions.WhoAsync(ctx) is not null) return Results.NoContent(); // another click, or a tab that is open already
            Guid user;
            await using (var start = data.CreateCommand("select app.demo_start(@n)"))
            {
                start.Parameters.AddWithValue("n", b.Language == "sl" ? "Predstavitev" : "Demo visitor");
                try { user = (Guid)(await start.ExecuteScalarAsync())!; }
                catch (PostgresException e) when (e.SqlState == "42501") { return Results.Text("The demo is not available on this server because other accounts exist.", statusCode: StatusCodes.Status409Conflict); }
                catch (PostgresException e) when (e.SqlState == "53400") { return Results.Text("The demo is in use by many visitors. Try again later.", statusCode: StatusCodes.Status503ServiceUnavailable); }
            }
            await db.AsUserAsync(user, async (c, t) => { await SampleData.FillAsync(c, t, b.Language); return true; });
            await sessions.StartAsync(ctx, user, "Demo");
            return Results.NoContent();
        }).RequireRateLimiting(StartPolicy);
    }
}

/// <summary>
/// On a demo server nothing is taken from a visitor that others could get to see or that costs something: no files, no invitations, no
/// programs, no addresses to be read from outside, no ways to sign in.
/// </summary>
public sealed partial class DemoMiddleware(RequestDelegate next, IConfiguration config)
{
    public const string Refusal = "This function is not available in the demo.";

    [GeneratedRegex(@"^/(auth/(local|login|callback)|agent|api/(documents|document-versions|receipts/scans|agents|backups|calendar/feed|plugins|sign-in|sources|integrations|invites|invitations|community-links|communities/[^/]+/(invites|links)))(/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Closed();

    public static bool Refuses(string method, string path) => !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) && !HttpMethods.IsOptions(method) && Closed().IsMatch(path);

    public Task InvokeAsync(HttpContext ctx)
    {
        if (Demo.Minutes(config) is null || !Refuses(ctx.Request.Method, ctx.Request.Path.Value ?? "")) return next(ctx);
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return ctx.Response.WriteAsync(Refusal);
    }
}

/// <summary>Deletes the accounts of visitors whose time is over.</summary>
public sealed class DemoClearing(NpgsqlDataSource data, IConfiguration config, ILogger<DemoClearing> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (Demo.Minutes(config) is not { } minutes) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                var (_, left, why) = await ClearAsync(data, minutes, stop);
                if (left > 0) log.LogWarning("{Count} demo accounts could not be deleted: {Reason}", left, why);
            }
            catch (Exception e) when (e is NpgsqlException or TimeoutException) { log.LogWarning("Demo accounts were not cleared: {Reason}", e.GetType().Name); }
        }
        while (await timer.WaitForNextTickAsync(stop));
    }

    public static async Task<(int Gone, int Left, string? Why)> ClearAsync(NpgsqlDataSource data, int minutes, CancellationToken ct = default)
    {
        // The function sets whose data it deletes for the length of a transaction.
        await using var conn = await data.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        (int, int, string?) done;
        await using (var cmd = new NpgsqlCommand("select r_gone, r_left, r_why from app.demo_clear(@m)", conn, tx))
        {
            cmd.Parameters.AddWithValue("m", minutes);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            done = (r.GetInt32(0), r.GetInt32(1), r.IsDBNull(2) ? null : r.GetString(2));
        }
        await tx.CommitAsync(ct);
        return done;
    }
}
