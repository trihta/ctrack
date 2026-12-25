using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ctrack.Core;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <param name="Kinds">payments, documents, warranties, food, projects, plugins.</param>
/// <param name="Amounts">Whether the titles of payments have their amount.</param>
public sealed record CalendarFeedBody(string[]? Kinds, bool Amounts = false);

/// <summary>The dates the app knows, for its own page and as an address other calendars read (iCalendar, RFC 5545). docs/calendar.md</summary>
public static class CalendarEndpoints
{
    /// <summary>What can be chosen for the feed, and the kinds of dates behind it (app.calendar).</summary>
    private static readonly Dictionary<string, string[]> Kinds = new()
    {
        ["payments"] = ["planned", "loan", "source"], ["documents"] = ["document", "notice"], ["warranties"] = ["warranty"], ["food"] = ["food"], ["projects"] = ["project-start", "project-end"], ["plugins"] = ["plugin"],
    };

    /// <summary>The words in front of a name. The feed is made here, so these few texts are not among the app's own.</summary>
    private static readonly Dictionary<string, (string En, string Sl)> Words = new()
    {
        ["planned"] = ("Due", "Zapade"), ["loan"] = ("Instalment", "Obrok"), ["document"] = ("Ends", "Poteče"), ["notice"] = ("Last day to give notice", "Zadnji dan za odpoved"),
        ["warranty"] = ("Warranty ends", "Garancija poteče"), ["source"] = ("Allow access again", "Znova dovolite dostop"), ["food"] = ("Best before", "Uporabno do"), ["plugin"] = ("Date", "Datum"), ["project-start"] = ("Starts", "Začetek"), ["project-end"] = ("Finished by", "Zaključek do"),
    };

    private static Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) =>
        Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), work));

    private static bool Good(CalendarFeedBody b) => b.Kinds is { Length: > 0 } k && k.Distinct().Count() == k.Length && k.All(x => x is not null && Kinds.ContainsKey(x));

    public static void MapCalendarEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/calendar").RequireAuthorization();

        api.MapGet("", (DateOnly from, DateOnly to, HttpContext ctx, Db db) =>
            to < from || to.DayNumber - from.DayNumber > 400
                ? Task.FromResult(Results.BadRequest("Choose a shorter period"))
                : Run(ctx, db, async (c, t) => Results.Ok(await Cmd(c, t, """
                    select r_kind as kind, r_id as id, r_on as "on", r_title as title, r_minor as minor, r_currency as currency, r_community as "communityId", r_mine as mine
                    from app.calendar(@from, @to) order by r_on, r_kind, lower(r_title), r_id
                    """).P("from", from, NpgsqlDbType.Date).P("to", to, NpgsqlDbType.Date).RowsAsync())));

        api.MapGet("/feed", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(new { feed = await Cmd(c, t, """select kinds, amounts, created_at as "createdAt", last_read_at as "lastReadAt" from app.calendar_feeds""").RowAsync() })));

        // A new address each time: the one before stops at once. It is shown now and never again.
        api.MapPost("/feed", (CalendarFeedBody b, HttpContext ctx, Db db) => !Good(b)
            ? Task.FromResult(Results.BadRequest("Choose what the calendar shows"))
            : Run(ctx, db, async (c, t) =>
            {
                var secret = RandomNumberGenerator.GetBytes(32);
                await Cmd(c, t, "delete from app.calendar_feeds where user_id = app.current_user_id()").ExecuteNonQueryAsync();
                await Cmd(c, t, "insert into app.calendar_feeds (token_hash, kinds, amounts) values (@hash, @kinds, @amounts)").P("hash", SHA256.HashData(secret), NpgsqlDbType.Bytea)
                    .P("kinds", b.Kinds, NpgsqlDbType.Array | NpgsqlDbType.Text).P("amounts", b.Amounts, NpgsqlDbType.Boolean).ExecuteNonQueryAsync();
                await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "calendar.feed", ctx.User.UserId().ToString());
                return Results.Ok(new { path = $"/api/calendar/feed/{WebEncoders.Base64UrlEncode(secret)}.ics" });
            }));

        api.MapPut("/feed", (CalendarFeedBody b, HttpContext ctx, Db db) => !Good(b)
            ? Task.FromResult(Results.BadRequest("Choose what the calendar shows"))
            : Run(ctx, db, async (c, t) => await Cmd(c, t, "update app.calendar_feeds set kinds = @kinds, amounts = @amounts where user_id = app.current_user_id()")
                .P("kinds", b.Kinds, NpgsqlDbType.Array | NpgsqlDbType.Text).P("amounts", b.Amounts, NpgsqlDbType.Boolean).ExecuteNonQueryAsync() == 0 ? Results.NotFound() : Results.NoContent()));

        api.MapDelete("/feed", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            await Cmd(c, t, "delete from app.calendar_feeds where user_id = app.current_user_id()").ExecuteNonQueryAsync();
            return Results.NoContent();
        }));

        // For calendars: no cookie, the secret in the address is all there is. A wrong one looks like a page that isn't there.
        app.MapGet("/api/calendar/feed/{name}.ics", async (string name, HttpContext ctx, NpgsqlDataSource data, Db db) =>
        {
            byte[] secret;
            try { secret = name.Length == 43 ? WebEncoders.Base64UrlDecode(name) : []; } catch (FormatException) { secret = []; }
            if (secret.Length != 32) return Results.NotFound();

            await using var open = data.CreateCommand("select r_user, r_kinds, r_amounts, r_language from app.calendar_feed_open(@hash)");
            open.Parameters.AddWithValue("hash", SHA256.HashData(secret));
            Guid user;
            string[] kinds;
            bool amounts, slovenian;
            await using (var r = await open.ExecuteReaderAsync(ctx.RequestAborted))
            {
                if (!await r.ReadAsync(ctx.RequestAborted)) return Results.NotFound();
                (user, kinds, amounts, slovenian) = (r.GetGuid(0), r.GetFieldValue<string[]>(1), r.GetBoolean(2), r.GetString(3) == "sl");
            }
            var rows = await db.AsUserAsync(user, (c, t) => Cmd(c, t, """
                select r_kind as kind, r_id as id, r_on as "on", r_title as title, r_minor as minor, r_currency as currency
                from app.calendar(current_date - 31, current_date + 396) where r_kind = any (@kinds) order by r_on, r_kind, r_title, r_id limit 5000
                """).P("kinds", kinds.SelectMany(k => Kinds[k]).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text).RowsAsync());
            ctx.Response.Headers.CacheControl = "private, no-store";
            ctx.Response.Headers["X-Robots-Tag"] = "noindex";
            return Results.Text(Ics(rows, amounts, slovenian, DateTime.UtcNow), "text/calendar", Encoding.UTF8);
        }).AllowAnonymous();
    }

    /// <summary>Whole-day events that don't make anybody busy.</summary>
    public static string Ics(IEnumerable<Dictionary<string, object?>> rows, bool amounts, bool slovenian, DateTime now)
    {
        var s = new StringBuilder();
        void Line(string text) => s.Append(Fold(text)).Append("\r\n");
        Line("BEGIN:VCALENDAR");
        Line("VERSION:2.0");
        Line("PRODID:-//cTrack//Calendar//EN");
        Line("METHOD:PUBLISH");
        Line("X-WR-CALNAME:cTrack");
        Line("REFRESH-INTERVAL;VALUE=DURATION:PT6H");
        Line("X-PUBLISHED-TTL:PT6H");
        foreach (var e in rows)
        {
            var (kind, on) = ((string)e["kind"]!, (DateOnly)e["on"]!);
            var word = slovenian ? Words[kind].Sl : Words[kind].En;
            var amount = amounts && e["minor"] is long minor
                ? $", {(minor / 100m).ToString("N2", slovenian ? Slovenian : CultureInfo.InvariantCulture)} {e["currency"]}" : "";
            Line("BEGIN:VEVENT");
            Line($"UID:{kind}-{e["id"]}-{on:yyyyMMdd}@ctrack");
            Line($"DTSTAMP:{now:yyyyMMdd'T'HHmmss'Z'}");
            Line($"DTSTART;VALUE=DATE:{on:yyyyMMdd}");
            Line($"DTEND;VALUE=DATE:{on.AddDays(1):yyyyMMdd}");
            Line($"SUMMARY:{Escape(kind == "source" ? word : $"{word}: {e["title"]}{amount}") /* not at which bank: other services read this */}");
            Line("TRANSP:TRANSPARENT");
            Line("END:VEVENT");
        }
        Line("END:VCALENDAR");
        return s.ToString();
    }

    private static readonly NumberFormatInfo Slovenian = new() { NumberDecimalSeparator = ",", NumberGroupSeparator = "." };

    /// <summary>A name can't end its line and begin another property.</summary>
    private static string Escape(string text)
    {
        var s = new StringBuilder();
        foreach (var ch in text.ReplaceLineEndings("\n"))
            s.Append(ch switch { '\\' => "\\\\", ';' => "\\;", ',' => "\\,", '\n' => "\\n", _ when char.IsControl(ch) => " ", _ => ch.ToString() });
        return s.ToString();
    }

    /// <summary>No line is longer than 75 bytes; the next one goes on after a space. Never in the middle of a character.</summary>
    private static string Fold(string line)
    {
        if (Encoding.UTF8.GetByteCount(line) <= 75) return line;
        var s = new StringBuilder();
        var bytes = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > 75) { s.Append("\r\n "); bytes = 1; }
            s.Append(rune.ToString());
            bytes += rune.Utf8SequenceLength;
        }
        return s.ToString();
    }
}
