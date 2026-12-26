using System.Net.Sockets;
using Ctrack.DockerGate;

// The only service that can reach Docker, and so the only one that could do anything to the server. It offers the admin
// console four things and no more: how Talerino's own containers are doing, what they log, restarting some of them, and starting and
// stopping the plugins that the stack file has put there.
// docs/security-privacy.md ("The Docker gate") says what that is worth to an attacker.
var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Services.AddSingleton(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    return new DockerApi(config["Gate:Socket"] ?? "/var/run/docker.sock", config["Gate:Project"] ?? "ctrack", sp.GetRequiredService<ILogger<DockerApi>>());
});

var app = builder.Build();

app.Use(async (ctx, next) =>
{
    try { await next(ctx); }
    // Docker's own words never go out: they can name anything on the server.
    catch (Exception e) when (e is HttpRequestException or SocketException or IOException or InvalidDataException or System.Text.Json.JsonException)
    {
        app.Logger.LogError("Docker cannot be used: {Kind}", e.GetType().Name);
        if (!ctx.Response.HasStarted) ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
    }
    catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
    {
        app.Logger.LogError("Docker took too long to answer");
        if (!ctx.Response.HasStarted) ctx.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
    }
});

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapGet("/services", async (DockerApi docker, CancellationToken ct) => Results.Ok(await docker.ServicesAsync(ct)));

app.MapGet("/logs", async (DockerApi docker, string? service, DateTimeOffset? since, DateTimeOffset? until, string? level, string? text, int? limit, CancellationToken ct) =>
    text is { Length: > 100 } ? Results.BadRequest()
    : await docker.LogsAsync(new LogQuery(string.IsNullOrEmpty(service) ? null : service, since, until, level, text, Math.Clamp(limit ?? 200, 1, 1000)), ct) is { } page
        ? Results.Ok(page) : Results.NotFound());

app.MapPost("/services/{service}/restart", async (DockerApi docker, string service) => await docker.RestartAsync(service) switch
{
    RestartResult.Done => Results.NoContent(),
    RestartResult.Started => Results.Accepted(),
    RestartResult.NotAllowed => Results.StatusCode(StatusCodes.Status403Forbidden),
    _ => Results.NotFound(),
});

app.MapPost("/plugins/{id}/{what:regex(^(start|stop)$)}", async (DockerApi docker, string id, string what) => await docker.SwitchPluginAsync(id, what == "start") switch
{
    RestartResult.Done => Results.NoContent(),
    RestartResult.NotAllowed => Results.StatusCode(StatusCodes.Status403Forbidden),
    _ => Results.NotFound(),
});

await app.RunAsync();
