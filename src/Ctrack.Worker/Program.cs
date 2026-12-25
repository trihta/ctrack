using Ctrack.Core;
using Ctrack.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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

// Banks, through the plugin that holds the keys or the person's own computer (docs/bank-plugin.md).
builder.Services.AddSingleton(sp => BankPlugin.At(builder.Configuration["Bank:Plugin"], new BankRelay(sp.GetRequiredService<Db>())));
builder.Services.AddSingleton<IIntegrationProvider, BankPluginProvider>();
builder.Services.AddHostedService<BankSchedule>();

builder.Services.AddHostedService<JobRunner>();
builder.Services.AddSingleton<ReceiptRetention>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ReceiptRetention>());

builder.Services.AddSingleton<ExchangeRates>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ExchangeRates>());

await builder.Build().RunAsync();
