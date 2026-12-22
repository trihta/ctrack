using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Ctrack.ReceiptAgent;

namespace Ctrack.Tests;

/// <summary>The real model host with a real process: a script in the place of llama-server that only answers "healthy".</summary>
public sealed class ModelHostTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ctrack-model-").FullName;
    private readonly AgentConfig _config;

    public ModelHostTests()
    {
        _config = AgentConfig.Load(Path.Combine(_dir, "agent.json"));
        _config.Llama = new LlamaOptions { Executable = "llama-server", Model = "model", Mmproj = "mmproj", Port = FreePort() };
        foreach (var name in new[] { "model", "mmproj" }) File.WriteAllText(Path.Combine(_dir, name), "");
        var script = Path.Combine(_dir, "llama-server");
        File.WriteAllText(script, """
            #!/bin/sh
            cd "$(dirname "$0")"
            echo "$$ $*" >> starts
            [ -e broken ] && exit 1
            while [ "$1" != "--port" ]; do shift; done
            exec python3 -c '
            import sys, http.server
            class Healthy(http.server.BaseHTTPRequestHandler):
                def do_GET(self): self.send_response(200); self.end_headers()
                def log_message(self, *a): pass
            http.server.HTTPServer(("127.0.0.1", int(sys.argv[1])), Healthy).serve_forever()
            ' "$2"
            """);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private string Broken => Path.Combine(_dir, "broken");
    private string[] Starts => File.ReadAllLines(Path.Combine(_dir, "starts"));
    private Process LastStarted() => Process.GetProcessById(int.Parse(Starts[^1].Split(' ')[0]));

    private async Task KillAsync()
    {
        using var process = LastStarted();
        process.Kill();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(300); // the host's own view of it
    }

    [Fact]
    public async Task Failed_restart_does_not_block_the_next_ones()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var host = new LlamaModelHost(_config, TextWriter.Null);
        await host.ApplyAsync(null, null, CancellationToken.None);
        File.WriteAllText(Broken, "");
        await KillAsync();
        for (var i = 0; i < 2; i++)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.EnsureRunningAsync(CancellationToken.None));
            Assert.Contains("exit code 1", error.Message); // really started again, and the reason is the model's
        }
        File.Delete(Broken);
        await host.EnsureRunningAsync(CancellationToken.None);
        Assert.Equal(4, Starts.Length);
        using (var running = LastStarted()) Assert.False(running.HasExited);
        await host.EnsureRunningAsync(CancellationToken.None); // runs: nothing to do
        Assert.Equal(4, Starts.Length);
    }

    [Fact]
    public async Task Settings_that_failed_are_used_for_the_next_try()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var host = new LlamaModelHost(_config, TextWriter.Null);
        await host.ApplyAsync(1, 2048, CancellationToken.None);
        File.WriteAllText(Broken, "");
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ApplyAsync(2, 4096, CancellationToken.None));
        File.Delete(Broken);
        await host.EnsureRunningAsync(CancellationToken.None);
        Assert.Contains("-c 4096", Starts[^1]);
        Assert.EndsWith("-t 2", Starts[^1]);
    }

    /// <summary>A model server left behind by an agent that was killed answers on the usual port.</summary>
    [Fact]
    public async Task Another_server_on_the_port_is_not_taken_for_the_model()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using (var old = new LlamaModelHost(_config, TextWriter.Null))
        {
            await old.ApplyAsync(null, null, CancellationToken.None);
            await using var host = new LlamaModelHost(_config, TextWriter.Null);
            await host.ApplyAsync(null, null, CancellationToken.None);
            await Task.Delay(1000); // one that can't have the port has ended by now
            using var running = LastStarted();
            Assert.False(running.HasExited);
            Assert.DoesNotContain($"--port {_config.Llama.Port} ", Starts[^1]);
            Assert.Contains($"--port {_config.Llama.Port} ", Starts[0]);
        }
    }

    [Fact]
    public async Task Model_server_of_somebody_else_is_never_started_or_missed()
    {
        _config.Llama.ExternalUrl = "http://127.0.0.1:9";
        var log = new StringWriter();
        await using var host = new LlamaModelHost(_config, log);
        await host.ApplyAsync(null, null, CancellationToken.None);
        await host.EnsureRunningAsync(CancellationToken.None);
        Assert.DoesNotContain("stopped", log.ToString());
    }
}
