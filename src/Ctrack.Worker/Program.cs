using Ctrack.Core;
using Ctrack.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

var builder = Host.CreateApplicationBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Worker")
    ?? throw new InvalidOperationException("ConnectionStrings:Worker is not set");
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<Db>();
builder.Services.AddSingleton<CredentialProtector>();

// Job handlers. Add one class per job kind.
builder.Services.AddSingleton<IJobHandler, PingJob>();
builder.Services.AddSingleton<IJobHandler, IntegrationSyncJob>();
builder.Services.AddSingleton<IJobHandler, BarcodeLookupJob>();
builder.Services.AddSingleton<IJobHandler, ReceiptScanJob>();

// Receipt reading (OCR). Without a configured reader, scans fail with a clear message.
if (!string.IsNullOrWhiteSpace(builder.Configuration["Receipts:Azure:Endpoint"]))
    builder.Services.AddSingleton<IReceiptReader, AzureReceiptReader>();

// One shared HttpClient for outbound calls (Open Food Facts, providers).
builder.Services.AddSingleton(_ =>
{
    var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    http.DefaultRequestHeaders.UserAgent.ParseAdd("ctrack/0.1 (self-hosted budget app)");
    return http;
});

// Plugins that may enter payments, such as the bank (docs/plugins.md).
builder.Services.AddSingleton(sp => new PluginClient(PluginClient.Way(), builder.Configuration["Plugins:Address"], new PluginRelay(sp.GetRequiredService<Db>()), sp.GetRequiredService<ILogger<PluginClient>>()));
foreach (var plugin in Ctrack.Plugins.Plugin.All.Where(p => p.May.Contains("add:entries")))
    builder.Services.AddSingleton<IIntegrationProvider>(sp => new PluginSourceProvider(plugin, sp.GetRequiredService<Db>(), sp.GetRequiredService<PluginClient>()));
builder.Services.AddHostedService<SourceSchedule>();

builder.Services.AddHostedService<JobRunner>();
builder.Services.AddSingleton<ReceiptRetention>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ReceiptRetention>());

builder.Services.AddSingleton<ExchangeRates>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ExchangeRates>());
// The address of a copy of one's own, or "off"; empty means the usual one.
builder.Services.AddHostedService(sp => new MoreRates(sp.GetRequiredService<Npgsql.NpgsqlDataSource>(), sp.GetRequiredService<HttpClient>(),
    builder.Configuration["Rates:Address"] is { Length: > 0 } address ? address : MoreRates.Usual, sp.GetRequiredService<ILogger<MoreRates>>()));

await builder.Build().RunAsync();
