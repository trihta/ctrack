using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace Ctrack.ReceiptAgent;

/// <summary>What is done to the model's process besides starting it. Tests put failures here.</summary>
internal sealed class ModelProcess
{
    private bool _told;
    public Action<Process> Kill { get; init; } = process => process.Kill(entireProcessTree: true);
    /// <summary>Makes the process end when this program is killed; false when that couldn't be set up.</summary>
    public Func<Process, bool> Protect { get; init; } = process => !OperatingSystem.IsWindows() || EndWithParent.Add(process);

    /// <summary>A failure costs only this protection, not the model. It is said once, not at every start.</summary>
    public void ProtectOrSay(Process process, TextWriter log)
    {
        if (Protect(process) || _told) return;
        _told = true;
        log.WriteLine("Windows did not accept that the local model ends together with the agent: if the agent is killed, llama-server can stay behind.");
    }
}

/// <summary>Starts the bundled llama-server on 127.0.0.1, waits until the model is loaded, and stops it on exit.</summary>
public sealed class LlamaServer : IAsyncDisposable
{
    private readonly ModelProcess _rules;
    private readonly Queue<string> _tail = new();
    private Process? _process;
    private bool _ready;

    private LlamaServer(ModelProcess rules) => _rules = rules;

    /// <summary>Loaded, and the process started here has not ended. A server that somebody else runs counts as running.</summary>
    public bool IsRunning => _ready && _process is not { HasExited: true };

    public Uri BaseAddress { get; private set; } = new("http://127.0.0.1/");

    public static async Task<LlamaServer> StartAsync(AgentConfig config, TextWriter log, CancellationToken ct)
    {
        var server = Launch(config, log, new ModelProcess());
        try { await server.WaitUntilReadyAsync(log, ct); }
        catch { await server.DisposeAsync(); throw; }
        return server;
    }

    /// <summary>Starts the process; the model still has to load (<see cref="WaitUntilReadyAsync"/>). The caller ends it, whatever happens.</summary>
    internal static LlamaServer Launch(AgentConfig config, TextWriter log, ModelProcess rules)
    {
        var server = new LlamaServer(rules);
        var o = config.Llama;
        if (!string.IsNullOrWhiteSpace(o.ExternalUrl))
        {
            server.BaseAddress = new Uri(o.ExternalUrl.TrimEnd('/') + "/");
            log.WriteLine($"Using model server at {server.BaseAddress}");
            server._ready = true;
            return server;
        }

        var exe = config.Resolve(o.Executable);
        var model = config.Resolve(o.Model);
        var mmproj = config.Resolve(o.Mmproj);
        foreach (var (what, path) in new[] { ("llama-server", exe), ("model", model), ("vision projector", mmproj) })
            if (!File.Exists(path)) throw new FileNotFoundException($"The {what} was not found at {path}. Is the bundle complete?");

        if (OperatingSystem.IsWindows() && VisualCppProblem(Path.GetDirectoryName(exe)!, name => NativeLibrary.TryLoad(name, out _)) is { } problem)
            throw new InvalidOperationException(problem);

        // One left behind by an agent that was killed may still have the usual port, and would answer in our model's place.
        var port = FreePort(o.Port);
        if (port != o.Port) log.WriteLine($"Port {o.Port} is in use; the local model uses {port}.");
        var psi = HiddenProgram.Info(exe, "-m", model, "--mmproj", mmproj, "--host", "127.0.0.1", "--port", port.ToString(),
            "-c", o.ContextSize.ToString(), "--jinja");
        psi.WorkingDirectory = Path.GetDirectoryName(exe)!;
        if (o.Threads > 0) { psi.ArgumentList.Add("-t"); psi.ArgumentList.Add(o.Threads.ToString()); }
        foreach (var a in o.ExtraArgs) psi.ArgumentList.Add(a);
        // Bundled shared libraries live next to the server binary.
        if (OperatingSystem.IsLinux())
            psi.Environment["LD_LIBRARY_PATH"] = psi.WorkingDirectory + Path.PathSeparator + Environment.GetEnvironmentVariable("LD_LIBRARY_PATH");

        log.WriteLine($"Starting local model ({Path.GetFileName(model)}) ...");
        server._process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start llama-server");
        rules.ProtectOrSay(server._process, log);
        void Keep(string? line) { if (line is null) return; lock (server._tail) { server._tail.Enqueue(line); if (server._tail.Count > 30) server._tail.Dequeue(); } }
        server._process.OutputDataReceived += (_, e) => Keep(e.Data);
        server._process.ErrorDataReceived += (_, e) => Keep(e.Data);
        server._process.BeginOutputReadLine();
        server._process.BeginErrorReadLine();
        server.BaseAddress = new Uri($"http://127.0.0.1:{port}/");
        return server;
    }

    /// <summary>
    /// What to tell when Windows lacks the Visual C++ files that llama.cpp and the QR code reader need; they don't come with
    /// Windows. Without this llama-server just ends, with nothing but a number.
    /// </summary>
    internal static string? VisualCppProblem(string serverDir, Func<string, bool> loads) =>
        new[] { "msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll" }.All(name => loads(name) || File.Exists(Path.Combine(serverDir, name))) ? null
            : "This computer lacks the Microsoft Visual C++ Redistributable (x64). Install it from https://aka.ms/vs/17/release/vc_redist.x64.exe, then start the agent again.";

    /// <summary>The port, or the next one that nothing listens on. Only looks: the agent itself never listens.</summary>
    private static int FreePort(int first)
    {
        HashSet<int> used;
        try { used = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(l => l.Port).ToHashSet(); }
        catch (NetworkInformationException) { return first; } // can't tell; a busy port makes llama-server end with an error
        return Enumerable.Range(first, 100).FirstOrDefault(port => port <= 65535 && !used.Contains(port), first);
    }

    internal async Task WaitUntilReadyAsync(TextWriter log, CancellationToken ct)
    {
        if (_ready) return; // somebody else's
        using var probe = new HttpClient { BaseAddress = BaseAddress, Timeout = TimeSpan.FromSeconds(5) };
        var deadline = DateTime.UtcNow.AddMinutes(5);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (_process!.HasExited)
            {
                string lastLines;
                lock (_tail) lastLines = string.Join(Environment.NewLine, _tail);
                throw new InvalidOperationException($"llama-server stopped (exit code {_process.ExitCode}):{Environment.NewLine}{lastLines}");
            }
            try
            {
                using var health = await probe.GetAsync("health", ct);
                // Still running: it has the port, so the answer was its own.
                if (health.IsSuccessStatusCode && !_process.HasExited) { _ready = true; log.WriteLine("Local model is ready."); return; }
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { }
            await Task.Delay(1000, ct);
        }
        throw new TimeoutException("The local model did not start within 5 minutes.");
    }

    /// <summary>Ends the process. Throws when it can't be ended; calling this again then tries again.</summary>
    public async ValueTask DisposeAsync()
    {
        _ready = false;
        if (_process is null) return;
        if (!_process.HasExited)
        {
            try { _rules.Kill(_process); }
            catch (InvalidOperationException) { } // it has just ended by itself
            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }
        _process.Dispose();
        _process = null;
    }
}
