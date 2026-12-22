using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Ctrack.ReceiptAgent;

/// <summary>Runs the agent under the Windows service manager: it starts, and on a service stop cancels the agent.</summary>
internal static class WindowsServiceHost
{
    public static async Task<int> RunAsync(Func<CancellationToken, Task<int>> agent, string name = ServiceManager.Name)
    {
        var worker = new Worker(agent);
        using var host = new HostBuilder()
            .UseWindowsService(o => o.ServiceName = name)
            .ConfigureServices(services => services.AddSingleton<IHostedService>(worker))
            .Build();
        worker.Lifetime = host.Services.GetService<IHostApplicationLifetime>();
        await host.RunAsync();
        return worker.ExitCode;
    }

    private sealed class Worker(Func<CancellationToken, Task<int>> agent) : BackgroundService
    {
        public IHostApplicationLifetime? Lifetime { get; set; }
        public int ExitCode { get; private set; }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            ExitCode = await agent(stoppingToken); // in service mode every failure comes back as a code
            // The service manager restarts a service only when its process ends without saying it stopped: do that
            // for a failure (1) or a folder that is busy (4). Not paired or token refused (2, 3): just stop.
            if (ExitCode is 1 or 4 && !stoppingToken.IsCancellationRequested) Environment.Exit(ExitCode);
            Lifetime!.StopApplication();
        }
    }
}
