using Ctrack.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Ctrack.PluginKit;

/// <summary>The program around a plugin: two addresses, nothing else. Contents are never logged.</summary>
public static class PluginHost
{
    /// <param name="make">Gets the settings and a log that takes fixed texts only.</param>
    public static Task RunAsync(string[] args, Func<Microsoft.Extensions.Configuration.IConfiguration, Action<string>, IPlugin> make)
    {
        var builder = WebApplication.CreateBuilder(args);
        ILogger? log = null;
        var plugin = make(builder.Configuration, text => log?.LogWarning("{Text}", text));
        return RunAsync(builder, plugin, app => log = app.Logger);
    }

    public static Task RunAsync(string[] args, IPlugin plugin) => RunAsync(WebApplication.CreateBuilder(args), plugin, _ => { });

    private static Task RunAsync(WebApplicationBuilder builder, IPlugin plugin, Action<WebApplication> built)
    {
        var about = Plugin.Find(plugin.Id) ?? throw new InvalidOperationException($"There is no plugins/{plugin.Id}/plugin.json");
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning).AddFilter("System.Net.Http", LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(k => { k.Limits.MaxRequestBodySize = 30 << 20; k.AddServerHeader = false; });
        var app = builder.Build();
        built(app);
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
