using System.Runtime.InteropServices;
using System.Text.Json;
using Ctrack.ReceiptAgent;
using Ctrack.Versions;

// ctrack receipt agent: reads receipt photos for ctrack with a local model on this computer.
//   ctrack-agent pair <server-url> <code> [--name "Home PC"]   link this agent to your ctrack account
//   ctrack-agent run                                         wait for receipts and read them (default)
//   ctrack-agent read <image or PDF>                         read one receipt and print the result (test)
//   ctrack-agent status                                      show settings and check the server
//   ctrack-agent service install|uninstall|start|stop|status run in the background without anyone signed in
//   ctrack-agent --version                                   the number of this build
// "run --service" is how the installed service starts the agent.
// Options: --config <path to agent.json>

if (PdfWorker.Run(args) is { } pdfExitCode) return pdfExitCode; // this start only opens a PDF
if (args is ["--version" or "version"]) { Console.WriteLine($"Talerino Agent - OCR, {Build.Name(Build.Text)}"); return 0; }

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

var command = argList.Count > 0 ? argList[0] : "run";
AgentConfig config;
var unreadable = false;
try { config = AgentConfig.Load(configPath); }
catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { (config, unreadable) = (AgentConfig.Defaults(configPath), true); }
// "run" says it where it says everything (a service: in the log). A service can be stopped and removed without the settings.
if (unreadable && command is not ("run" or "service")) { Console.Error.WriteLine(AgentConfig.Unreadable); return 2; }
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
            if (ServerAddress.Problem(serverUrl) is { } problem) { Console.Error.WriteLine(problem); return 2; }
            // A file of root's could not be read by the agent, which runs as the person.
            if (!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess
                && ServiceManager.InstallingUser(Environment.GetEnvironmentVariable, "root") is not "root" and var person)
            {
                Console.Error.WriteLine($"Run this without sudo, as {person}.");
                return 2;
            }
            using var held = SettingsChange.Begin(config, out var refused);
            if (held is null) { Console.Error.WriteLine(refused); return refused == SettingsChange.StopFirst ? 4 : 1; }
            var (agentId, token) = await CtrackClient.For(serverUrl, null).PairAsync(argList[2], name ?? Environment.MachineName, cts.Token);
            config.ServerUrl = ServerAddress.Clean(serverUrl);
            config.Token = token;
            config.Save();
            AgentStatusFile.ForgetRefusal(config.BaseDirectory);
            Console.WriteLine($"Paired as agent {agentId}. Settings saved to {config.Path}.");
            Console.WriteLine("Start it with: ctrack-agent run");
            return 0;
        }
        case "read":
        {
            if (argList.Count < 2) { Console.Error.WriteLine("Usage: ctrack-agent read <image or PDF>"); return 2; }
            var bytes = await File.ReadAllBytesAsync(argList[1], cts.Token);
            var type = bytes.AsSpan().StartsWith("%PDF-"u8) ? PdfPages.ContentType : "image/jpeg"; // pictures tell their kind themselves
            await using var llama = await LlamaServer.StartAsync(config, Console.Out, cts.Token);
            var model = new LlamaReceiptModel(LlamaReceiptModel.Client(llama.BaseAddress), contextSize: config.Llama.ContextSize);
            var started = DateTime.UtcNow;
            var result = await ReceiptReader.ReadAsync(model, bytes, type, config.MaxImageSide, DateOnly.FromDateTime(DateTime.Now), cts.Token, Console.Error);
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
            Console.WriteLine($"Program: {Build.Name(Build.Text)}");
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
    or TimeoutException or HttpRequestException or NotSupportedException or WrongBuildException;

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
        if (unreadable) { Problem(AgentConfig.Unreadable); return 2; }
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
        log.WriteLine($"Talerino Agent - OCR, {Build.Name(Build.Text)}, for {config.ServerUrl} (log: {log.LogDirectoryPath})");
        await using var host = new LlamaModelHost(config, log);
        var runner = new AgentRunner(CtrackClient.For(config.ServerUrl, config.Token), host, config, log, asService ? "service" : "cli");
        await runner.StartAndRunAsync(ct);
        return 0;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return 0; }
    catch (AgentUnauthorizedException ex) { Problem(ex.Message); return 3; }
    catch (Exception ex) when (Expected(ex)) { Problem(ex.Message); return 1; }
    catch (Exception ex) when (asService) { Problem($"error ({ex.GetType().Name})"); return 1; }
    finally { log?.Dispose(); }

    AgentLog OpenLog() => new(Console.Out, config.Resolve(config.LogDirectory));
}
