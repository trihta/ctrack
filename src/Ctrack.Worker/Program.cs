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

// One shared HttpClient for outbound calls (Open Food Facts, providers).
builder.Services.AddSingleton(_ =>
{
    var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    http.DefaultRequestHeaders.UserAgent.ParseAdd("ctrack/0.1 (self-hosted budget app)");
    return http;
});

// Integration providers (bank sync, receipt OCR, ...). None are registered yet.
// builder.Services.AddSingleton<IIntegrationProvider, SomeBankProvider>();

builder.Services.AddHostedService<JobRunner>();

await builder.Build().RunAsync();
