using Ctrack.Plugins;

// The pattern for a plugin: a small program that is only asked and only answers. It has no address, password or network of cTrack's
// database. docs/plugins.md
var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(k => { k.Limits.MaxRequestBodySize = 64 << 10; k.AddServerHeader = false; });
var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "ok", plugin = "example", contract = Plugin.CurrentContract }));

await app.RunAsync();
