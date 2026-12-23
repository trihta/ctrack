using Ctrack.Core;
using Npgsql;

namespace Ctrack.Api;

/// <summary>
/// The app says in which time zone the person is, so that "today" is their day, not the server's. PostgreSQL's own list decides what a
/// time zone is: it is the one that uses it, and .NET may have none in a container. Anything else is ignored.
/// </summary>
public sealed class TimeZoneMiddleware(RequestDelegate next, NpgsqlDataSource data)
{
    public const string HeaderName = "X-Time-Zone";
    private HashSet<string>? _known;

    public async Task InvokeAsync(HttpContext ctx)
    {
        if (ctx.User.Identity?.IsAuthenticated == true && ctx.Request.Headers[HeaderName].ToString() is { Length: > 0 and <= 64 } zone)
        {
            _known ??= await LoadAsync(ctx.RequestAborted);
            if (_known.TryGetValue(zone, out var name)) Db.TimeZone = name;
        }
        await next(ctx);
    }

    private async Task<HashSet<string>> LoadAsync(CancellationToken ct)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = data.CreateCommand("select name from pg_timezone_names");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) names.Add(r.GetString(0));
        return names;
    }
}
