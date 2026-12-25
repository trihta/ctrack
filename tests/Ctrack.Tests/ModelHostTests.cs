using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Ctrack.ReceiptAgent;

namespace Ctrack.Tests;

/// <summary>The real model host with a real process: a script in the place of llama-server that gives fixed answers.</summary>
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
            import json, os, sys, http.server
            class Healthy(http.server.BaseHTTPRequestHandler):
                def do_GET(self): self.send_response(200); self.end_headers()
                def do_POST(self):
                    if os.path.exists("crash"): os.remove("crash"); os._exit(9)
                    while size := int(self.rfile.readline(), 16): self.rfile.read(size + 2) # HttpClient sends JSON in chunks
                    self.rfile.readline()
                    answer = json.dumps(dict(store="LIPA", date=None, currency="EUR", total=1, lines=[]))
                    body = json.dumps(dict(choices=[dict(message=dict(content=answer))])).encode()
                    self.send_response(200); self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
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

    [Fact]
    public async Task Model_process_that_dies_during_a_read_is_replaced_and_asked_again()
    {
        if (!OperatingSystem.IsLinux()) return;
        var server = new AgentDesktopTests.FakeServer();
        var log = new StringWriter();
        await using var host = new LlamaModelHost(_config, log);
        var runner = new AgentRunner(new CtrackClient(new HttpClient(server) { BaseAddress = new Uri("http://localhost/") }, "ctra_test"), host, _config, log);
        File.WriteAllText(Path.Combine(_dir, "crash"), "");
        Assert.True(await runner.ProcessOnceAsync(CancellationToken.None));
        Assert.Equal(2, Starts.Length);
        Assert.Equal((1, 0), (AgentStatusFile.Read(_dir)!.Read, server.Errors.Count));
        Assert.DoesNotContain("LIPA", log.ToString());
    }

    /// <summary>Forgotten, it would keep its memory for as long as the computer runs, next to the new one.</summary>
    [Fact]
    public async Task Model_process_that_could_not_be_ended_is_ended_before_another_is_started()
    {
        if (!OperatingSystem.IsLinux()) return;
        var refuse = true;
        await using var host = new LlamaModelHost(_config, TextWriter.Null)
        {
            Process = new ModelProcess { Kill = process => { if (refuse) throw new Win32Exception(5); process.Kill(entireProcessTree: true); } },
        };
        await host.ApplyAsync(1, null, CancellationToken.None);
        using var old = LastStarted();
        await Assert.ThrowsAsync<Win32Exception>(() => host.ApplyAsync(2, null, CancellationToken.None));
        Assert.False(old.HasExited);
        Assert.Single(Starts);
        refuse = false;
        await host.EnsureRunningAsync(CancellationToken.None);
        Assert.True(old.WaitForExit(5000));
        Assert.EndsWith("-t 2", Starts[^1]);
        Assert.Equal(2, Starts.Length);
        Assert.True(host.IsRunning);
    }

    [Fact]
    public async Task Missing_protection_against_a_killed_agent_is_logged_once()
    {
        if (!OperatingSystem.IsLinux()) return;
        var log = new StringWriter();
        await using var host = new LlamaModelHost(_config, log) { Process = new ModelProcess { Protect = _ => false } };
        await host.ApplyAsync(1, null, CancellationToken.None);
        await host.ApplyAsync(2, null, CancellationToken.None);
        Assert.Equal(2, Starts.Length);
        Assert.Single(log.ToString().Split('\n'), line => line.Contains("llama-server can stay behind"));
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
        Assert.True(host.IsRunning);
        Assert.DoesNotContain("is not running", log.ToString());
    }
}
