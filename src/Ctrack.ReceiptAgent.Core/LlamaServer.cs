using System.Diagnostics;

namespace Ctrack.ReceiptAgent;

/// <summary>Starts the bundled llama-server on 127.0.0.1, waits until the model is loaded, and stops it on exit.</summary>
public sealed class LlamaServer : IAsyncDisposable
{
    private Process? _process;
    public bool HasExited => _process is null || _process.HasExited;

    public Uri BaseAddress { get; private set; } = new("http://127.0.0.1/");

    public static async Task<LlamaServer> StartAsync(AgentConfig config, TextWriter log, CancellationToken ct)
    {
        var server = new LlamaServer();
        var o = config.Llama;
        if (!string.IsNullOrWhiteSpace(o.ExternalUrl))
        {
            server.BaseAddress = new Uri(o.ExternalUrl.TrimEnd('/') + "/");
            log.WriteLine($"Using model server at {server.BaseAddress}");
            return server;
        }

        var exe = config.Resolve(o.Executable);
        var model = config.Resolve(o.Model);
        var mmproj = config.Resolve(o.Mmproj);
        foreach (var (what, path) in new[] { ("llama-server", exe), ("model", model), ("vision projector", mmproj) })
            if (!File.Exists(path)) throw new FileNotFoundException($"The {what} was not found at {path}. Is the bundle complete?");

        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in new[] { "-m", model, "--mmproj", mmproj, "--host", "127.0.0.1", "--port", o.Port.ToString(),
                                  "-c", o.ContextSize.ToString(), "--jinja" })
            psi.ArgumentList.Add(a);
        if (o.Threads > 0) { psi.ArgumentList.Add("-t"); psi.ArgumentList.Add(o.Threads.ToString()); }
        foreach (var a in o.ExtraArgs) psi.ArgumentList.Add(a);
        // Bundled shared libraries live next to the server binary.
        if (OperatingSystem.IsLinux())
            psi.Environment["LD_LIBRARY_PATH"] = psi.WorkingDirectory + Path.PathSeparator + Environment.GetEnvironmentVariable("LD_LIBRARY_PATH");

        log.WriteLine($"Starting local model ({Path.GetFileName(model)}) ...");
        server._process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start llama-server");
        var tail = new Queue<string>();
        void Keep(string? line) { if (line is null) return; lock (tail) { tail.Enqueue(line); if (tail.Count > 30) tail.Dequeue(); } }
        server._process.OutputDataReceived += (_, e) => Keep(e.Data);
        server._process.ErrorDataReceived += (_, e) => Keep(e.Data);
        server._process.BeginOutputReadLine();
        server._process.BeginErrorReadLine();
        server.BaseAddress = new Uri($"http://127.0.0.1:{o.Port}/");
        // Stopped while the model loads (a service stop): don't leave llama-server running.
        try { await server.WaitUntilReadyAsync(tail, log, ct); }
        catch { await server.DisposeAsync(); throw; }
        return server;
    }

    private async Task WaitUntilReadyAsync(Queue<string> tail, TextWriter log, CancellationToken ct)
    {
        using var probe = new HttpClient { BaseAddress = BaseAddress, Timeout = TimeSpan.FromSeconds(5) };
        var deadline = DateTime.UtcNow.AddMinutes(5);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (_process!.HasExited)
            {
                string lastLines;
                lock (tail) lastLines = string.Join(Environment.NewLine, tail);
                throw new InvalidOperationException($"llama-server stopped (exit code {_process.ExitCode}):{Environment.NewLine}{lastLines}");
            }
            try
            {
                using var health = await probe.GetAsync("health", ct);
                if (health.IsSuccessStatusCode) { log.WriteLine("Local model is ready."); return; }
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { }
            await Task.Delay(1000, ct);
        }
        throw new TimeoutException("The local model did not start within 5 minutes.");
    }

    public async ValueTask DisposeAsync()
    {
        if (_process is { HasExited: false })
        {
            try { _process.Kill(entireProcessTree: true); await _process.WaitForExitAsync(); }
            catch (InvalidOperationException) { }
        }
        _process?.Dispose();
    }
}
