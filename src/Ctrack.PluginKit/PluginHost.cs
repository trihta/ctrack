using Ctrack.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Ctrack.PluginKit;

/// <summary>What a plugin does. It gets everything it needs with the question and keeps nothing between two of them.</summary>
public interface IPlugin
{
    string Id { get; }
    Task<Answer> AnswerAsync(Ask ask, CancellationToken ct);
}

/// <summary>The program around a plugin: two addresses, nothing else. Contents are never logged.</summary>
public static class PluginHost
{
    public static Task RunAsync(string[] args, IPlugin plugin)
    {
        var about = Plugin.Find(plugin.Id) ?? throw new InvalidOperationException($"There is no plugins/{plugin.Id}/plugin.json");
        var builder = WebApplication.CreateBuilder(args);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning).AddFilter("System.Net.Http", LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(k => { k.Limits.MaxRequestBodySize = 30 << 20; k.AddServerHeader = false; });
        var app = builder.Build();
        app.MapGet("/health", () => Results.Ok(new { status = "ok", plugin = plugin.Id, contract = about.Contract }));
        app.MapPost("/v1/ask", async (HttpContext ctx) =>
        {
            try
            {
                var ask = await ctx.Request.ReadFromJsonAsync<Ask>(Wire.Json, ctx.RequestAborted);
                return ask is null ? Results.BadRequest() : Results.Json(await plugin.AnswerAsync(ask, ctx.RequestAborted), Wire.Json);
            }
            catch (Exception e) when (e is not OperationCanceledException and not BadHttpRequestException)
            {
                app.Logger.LogError("A question failed: {Kind}", e.GetType().Name); // not its text: it could quote contents
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }
        });
        return app.RunAsync();
    }
}
