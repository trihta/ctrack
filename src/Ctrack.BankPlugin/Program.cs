using System.Text.Json;
using Ctrack.Banking;

// Holds people's keys to their banks and reads their accounts through Enable Banking. cTrack asks; this program can ask cTrack nothing: it
// shares no network with the database and knows no names, only numbers of boxes. Every question about a box carries the person's part of its
// key, in the body, never in the address. What it can do is in Ctrack.Banking (Desk). docs/bank-plugin.md
var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning).AddFilter("System.Net.Http", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(k => { k.Limits.MaxRequestBodySize = 16 << 10; k.AddServerHeader = false; });
builder.Services.AddSingleton(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>().GetSection("Bank");
    return new Vault(config["Folder"] ?? "/data/bank", Vault.ReadKey(config["KeyFile"] ?? "/run/secrets/bank_key"));
});
builder.Services.AddSingleton(_ => Desk.Way());
builder.Services.AddSingleton(sp =>
{
    var log = sp.GetRequiredService<ILogger<Desk>>();
    void Say(string text) => log.LogWarning("{Text}", text);
    return new Desk(sp.GetRequiredService<Vault>(), new EnableBanking(sp.GetRequiredService<HttpClient>(), TimeProvider.System, Say), TimeProvider.System, Say);
});

var app = builder.Build();
app.Services.GetRequiredService<Vault>(); // without its key it doesn't start

app.MapGet("/health", () => Results.Ok(new { status = "ok", plugin = "enable-banking", contract = 1 }));

app.MapPost("/v1/boxes", async (PartBody b, Desk desk) => Part(b.Part) is { } part ? Results.Ok(new { box = await desk.CreateAsync(part) }) : Results.BadRequest());

app.MapPost("/v1/boxes/{id:guid}/{what}", async (Guid id, string what, JsonElement body, Desk desk) =>
{
    if (Part(body.Deserialize<PartBody>(Desk.Web)?.Part) is not { } part) return Results.Json(new { error = "gone" }, statusCode: StatusCodes.Status404NotFound);
    var reply = await desk.AnswerAsync(id, part, what, body.Deserialize<Ask>(Desk.Web)!);
    return reply.Body is null ? Results.StatusCode(reply.Status) : Results.Json(reply.Body, statusCode: reply.Status);
});

await app.RunAsync();

static byte[]? Part(string? text)
{
    try { return Convert.FromBase64String(text ?? "") is { Length: Vault.KeySize } part ? part : null; }
    catch (FormatException) { return null; }
}

public sealed record PartBody(string? Part);
