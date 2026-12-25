using System.Net;
using System.Net.Http.Json;
using System.Text;
using Ctrack.Api;
using Npgsql;

namespace Ctrack.Tests;

public sealed class CalendarTests
{
    private static readonly string[] Everything = ["payments", "documents", "warranties", "food", "projects"];

    private static async Task<string> DatesAsync(HttpClient who, string from, string to) => string.Join("; ", (await who.GetJsonAsync($"/api/calendar?from={from}&to={to}")).EnumerateArray()
        .Select(d => $"{d.GetProperty("on").GetString()} {d.GetProperty("kind").GetString()} {d.GetProperty("title").GetString()}"));

    [Fact]
    public async Task It_shows_what_is_due_with_repeats_and_only_to_those_who_may_see_it()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var (ana, bor) = (await api.UserAsync("ana"), await api.UserAsync("bor"));
        var (a, b) = (api.As(ana), api.As(bor));
        await a.PostJsonAsync("/api/planned", new { name = "Rent", nextDue = "2027-01-31", expectedMinor = 60000, intervalUnit = "month", intervalCount = 1 });
        await a.PostJsonAsync("/api/planned", new { name = "Roof", nextDue = "2027-02-10" });
        await a.PostJsonAsync("/api/projects", new { name = "Kitchen", currency = "EUR", startsOn = "2027-02-01", endsOn = "2027-06-30" });
        await Q.Exec(api.Db.ConnectionString("ctrack_app"), ana, $"insert into app.items (owner_id, name, warranty_until) values ('{ana}', 'Oven', '2027-03-01'); insert into app.items (owner_id, name, warranty_until, status) values ('{ana}', 'Old car', '2027-03-01', 'sold')");
        await Q.Exec(api.Db.ConnectionString("super"), null, $"insert into app.documents (owner_id, title, valid_until, notice_days) values ('{ana}', 'Insurance', '2027-03-20', 30)");

        // The 31st comes back after February; a payment without an amount is a date, too.
        Assert.Equal("2027-01-31 planned Rent; 2027-02-01 project-start Kitchen; 2027-02-10 planned Roof; 2027-02-18 notice Insurance; 2027-02-28 planned Rent; 2027-03-01 warranty Oven; 2027-03-20 document Insurance; 2027-03-31 planned Rent",
            await DatesAsync(a, "2027-01-01", "2027-03-31"));
        Assert.Equal("", await DatesAsync(b, "2027-01-01", "2027-03-31"));
        Assert.Equal(HttpStatusCode.BadRequest, (await a.GetAsync("/api/calendar?from=2027-01-01&to=2029-01-01")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.As(null).GetAsync("/api/calendar?from=2027-01-01&to=2027-02-01")).StatusCode);
    }

    [Fact]
    public async Task The_feed_opens_with_its_secret_only_and_shows_what_was_chosen()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var (ana, bor) = (await api.UserAsync("ana"), await api.UserAsync("bor"));
        var (a, b, nobody) = (api.As(ana), api.As(bor), api.As(null));
        var soon = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(20));
        await a.PostJsonAsync("/api/planned", new { name = "Rent; flat, 2", nextDue = $"{soon:yyyy-MM-dd}", expectedMinor = 123456, note = "secret note" });
        await a.PostJsonAsync("/api/projects", new { name = "Kitchen", currency = "EUR", endsOn = $"{soon:yyyy-MM-dd}" });
        await b.PostJsonAsync("/api/planned", new { name = "Bor's own", nextDue = $"{soon:yyyy-MM-dd}", expectedMinor = 1 });
        async Task<string> NewAsync(object body) => (await a.PostJsonAsync("/api/calendar/feed", body)).GetProperty("path").GetString()!;

        var path = await NewAsync(new { kinds = new[] { "payments" } });
        var answer = await nobody.GetAsync(path);
        Assert.Equal("text/calendar", answer.Content.Headers.ContentType!.MediaType);
        Assert.True(answer.Headers.CacheControl!.NoStore);
        var ics = await answer.Content.ReadAsStringAsync();
        Assert.Contains($"DTSTART;VALUE=DATE:{soon:yyyyMMdd}\r\n", ics);
        Assert.Contains("SUMMARY:Due: Rent\\; flat\\, 2\r\n", ics);
        foreach (var hidden in new[] { "Kitchen", "1,234", "secret note", "Bor" }) Assert.DoesNotContain(hidden, ics);

        // Another choice, the same address; Slovenian for whoever has it.
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync("/api/calendar/feed", new { kinds = Everything, amounts = true })).StatusCode);
        await a.PutAsJsonAsync("/api/preferences/defaults", new { language = "sl" });
        ics = await nobody.GetStringAsync(path);
        Assert.Contains("Zapade: Rent\\; flat\\, 2\\, 1.234\\,56 EUR", ics.Replace("\r\n ", ""));
        Assert.Contains("Kitchen", ics);

        // The hash can't be read, by nobody's role; others neither see nor change it.
        var app = api.Db.ConnectionString("ctrack_app");
        Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(app, ana, "select token_hash from app.calendar_feeds"))).SqlState);
        Assert.Equal(0L, await Q.Scalar<long>(app, bor, "select count(user_id) from app.calendar_feeds"));
        foreach (var role in new[] { "ctrack_admin", "ctrack_worker" })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(api.Db.ConnectionString(role), null, "select count(*) from app.calendar_feeds"))).SqlState);
        Assert.DoesNotContain(path[^47..^4], await (await a.GetAsync("/api/calendar/feed")).Content.ReadAsStringAsync());

        // Wrong, replaced, of somebody disabled, stopped: nothing there.
        async Task GoneAsync(string address) => Assert.Equal(HttpStatusCode.NotFound, (await nobody.GetAsync(address)).StatusCode);
        foreach (var wrong in new[] { "x", new string('A', 43), "../../me" }) await GoneAsync($"/api/calendar/feed/{wrong}.ics");
        var second = await NewAsync(new { kinds = Everything });
        await GoneAsync(path);
        await Q.Exec(api.Db.ConnectionString("super"), null, $"update app.users set status = 'disabled' where id = '{ana}'");
        await GoneAsync(second);
        await Q.Exec(api.Db.ConnectionString("super"), null, $"update app.users set status = 'active' where id = '{ana}'");
        Assert.Equal(HttpStatusCode.OK, (await nobody.GetAsync(second)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync("/api/calendar/feed")).StatusCode);
        await GoneAsync(second);
        foreach (var bad in new object[] { new { }, new { kinds = Array.Empty<string>() }, new { kinds = new[] { "entries" } }, new { kinds = new[] { "food", "food" } } })
            Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/api/calendar/feed", bad)).StatusCode);
    }

    [Fact]
    public void A_name_cannot_add_lines_and_long_ones_are_folded()
    {
        var on = new DateOnly(2027, 1, 31);
        var row = new Dictionary<string, object?> { ["kind"] = "planned", ["id"] = Guid.Empty, ["on"] = on, ["title"] = "Rent\r\nATTENDEE:mailto:x@example.com " + string.Concat(Enumerable.Repeat("čšž😀", 30)), ["minor"] = null, ["currency"] = "EUR" };
        var ics = CalendarEndpoints.Ics([row], true, false, new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc));
        var lines = ics.Split("\r\n");
        Assert.DoesNotContain(lines, l => l.StartsWith("ATTENDEE"));
        Assert.All(lines, l => Assert.True(Encoding.UTF8.GetByteCount(l) <= 75, l));
        Assert.Contains("Rent\\nATTENDEE:mailto:x@example.com " + string.Concat(Enumerable.Repeat("čšž😀", 30)), ics.Replace("\r\n ", ""));
        Assert.Contains("DTEND;VALUE=DATE:20270201", lines);
    }
}
