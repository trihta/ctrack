using System.Runtime.InteropServices;
using System.Text.Json;
using Ctrack.ReceiptAgent;

// ctrack receipt agent: reads receipt photos for ctrack with a local model on this computer.
//   ctrack-agent pair <server-url> <code> [--name "Home PC"]   link this agent to your ctrack account
//   ctrack-agent run                                         wait for receipts and read them (default)
//   ctrack-agent read <image>                                read one image and print the result (test)
//   ctrack-agent status                                      show settings and check the server
//   ctrack-agent service install|uninstall|start|stop|status run in the background without anyone signed in
// "run --service" is how the installed service starts the agent.
// Options: --config <path to agent.json>

var argList = args.ToList();
string? configPath = null;
var configIndex = argList.IndexOf("--config");
if (configIndex >= 0 && configIndex + 1 < argList.Count)
{
    configPath = argList[configIndex + 1];
    argList.RemoveRange(configIndex, 2);
}
string? name = null;
var nameIndex = argList.IndexOf("--name");
if (nameIndex >= 0 && nameIndex + 1 < argList.Count)
{
    name = argList[nameIndex + 1];
    argList.RemoveRange(nameIndex, 2);
}

var asService = argList.Remove("--service");

var config = AgentConfig.Load(configPath);
var command = argList.Count > 0 ? argList[0] : "run";
// Not disposed: Ctrl+C and process-exit handlers can run after Main has returned.
var cts = new CancellationTokenSource();
void Stop() { try { cts.Cancel(); } catch (ObjectDisposedException) { } }
Console.CancelKeyPress += (_, e) => { e.Cancel = true; Stop(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop();
// systemd (and `kill`) stop the agent with SIGTERM; without this .NET just ends the process.
using var sigterm = OperatingSystem.IsWindows() ? null
    : PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal => { signal.Cancel = true; Stop(); });

try
{
    switch (command)
    {
        case "pair":
        {
            if (argList.Count < 3) { Console.Error.WriteLine("Usage: ctrack-agent pair <server-url> <code> [--name \"Home PC\"]"); return 2; }
            var serverUrl = argList[1];
            if (!serverUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !serverUrl.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase))
            { Console.Error.WriteLine("Use the https:// address of your ctrack server."); return 2; }
            var (agentId, token) = await CtrackClient.For(serverUrl, null).PairAsync(argList[2], name ?? Environment.MachineName, cts.Token);
            config.ServerUrl = serverUrl.TrimEnd('/');
            config.Token = token;
            config.Save();
            Console.WriteLine($"Paired as agent {agentId}. Settings saved to {config.Path}.");
            Console.WriteLine("Start it with: ctrack-agent run");
            return 0;
        }
        case "read":
        {
            if (argList.Count < 2) { Console.Error.WriteLine("Usage: ctrack-agent read <image>"); return 2; }
            var bytes = await File.ReadAllBytesAsync(argList[1], cts.Token);
            var type = argList[1].EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
            await using var llama = await LlamaServer.StartAsync(config, Console.Out, cts.Token);
            var model = new LlamaReceiptModel(new HttpClient { BaseAddress = llama.BaseAddress, Timeout = TimeSpan.FromMinutes(10) });
            var started = DateTime.UtcNow;
            var result = await ReceiptReader.ReadAsync(model, bytes, type, config.MaxImageSide, DateOnly.FromDateTime(DateTime.Now), cts.Token);
            Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // show č, š, ž as they are
            }));
            Console.WriteLine($"Read in {(DateTime.UtcNow - started).TotalSeconds:0} s");
            return 0;
        }
        case "status":
        {
            Console.WriteLine($"Config:  {config.Path}");
            Console.WriteLine($"Server:  {(config.ServerUrl.Length > 0 ? config.ServerUrl : "(not paired)")}");
            Console.WriteLine($"Paired:  {(config.Token.Length > 0 ? "yes" : "no")}");
            Console.WriteLine($"Model:   {config.Resolve(config.Llama.Model)} ({(File.Exists(config.Resolve(config.Llama.Model)) ? "found" : "MISSING")})");
            if (config.ServerUrl.Length > 0)
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                var health = await http.GetAsync(config.ServerUrl + "/health", cts.Token);
                Console.WriteLine($"Reachable: {(health.IsSuccessStatusCode ? "yes" : $"no ({(int)health.StatusCode})")}");
            }
            return 0;
        }
        case "run":
            return asService && OperatingSystem.IsWindows()
                ? await WindowsServiceHost.RunAsync(RunAgentAsync)
                : await RunAgentAsync(cts.Token);
        case "service":
            return ServiceCli.Run(argList.Count > 1 ? argList[1] : "", config, configIndex >= 0);
        default:
            Console.Error.WriteLine($"Unknown command '{command}'. Commands: pair, run, read, status, service.");
            return 2;
    }
}
catch (AgentUnauthorizedException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 3;
}
catch (OperationCanceledException) when (cts.IsCancellationRequested)
{
    return 0;
}
catch (Exception ex) when (Expected(ex))
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

static bool Expected(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidOperationException
    or TimeoutException or HttpRequestException or NotSupportedException;

async Task<int> RunAgentAsync(CancellationToken ct)
{
    // A service has no console: what stops it from running goes to the log file too.
    AgentLog? log = asService ? OpenLog() : null;
    void Problem(string message)
    {
        if (asService) log!.WriteLine(message);
        else Console.Error.WriteLine(message);
    }

    try
    {
        if (config.Token.Length == 0 || config.ServerUrl.Length == 0)
        {
            Problem("This agent is not paired yet. Get a pairing code in ctrack's receipt agent settings, then run:");
            Problem("  ctrack-agent pair https://your-ctrack-server <code>");
            return 2;
        }
        // Before the model starts: a second agent (service and app, two terminals) would fight over it.
        using var instance = InstanceLock.TryAcquire(config.BaseDirectory);
        if (instance is null)
        {
            Problem("Another ctrack agent is already running in this folder (see status.json).");
            return 4;
        }
        log ??= OpenLog();
        log.WriteLine($"ctrack receipt agent {CtrackClient.Version} for {config.ServerUrl} (log: {log.LogDirectoryPath})");
        await using var host = new LlamaModelHost(config, log);
        var runner = new AgentRunner(CtrackClient.For(config.ServerUrl, config.Token), host, config, log, asService ? "service" : "cli");
        // First heartbeat: fetch the settings managed in the app, then start the model with them.
        // If the server can't be reached yet, start the model with local settings and keep retrying.
        try { await runner.HeartbeatAsync(ct, force: true); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.WriteLine($"{DateTime.Now:HH:mm:ss} server not reachable yet; starting with local settings and retrying");
            await runner.StartModelAsync(ct);
        }
        await runner.RunAsync(ct);
        return 0;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return 0; }
    catch (AgentUnauthorizedException ex) { Problem(ex.Message); return 3; }
    catch (Exception ex) when (Expected(ex)) { Problem(ex.Message); return 1; }
    catch (Exception ex) when (asService) { Problem($"error ({ex.GetType().Name})"); return 1; }
    finally { log?.Dispose(); }

    AgentLog OpenLog() => new(Console.Out, config.Resolve(config.LogDirectory));
}
