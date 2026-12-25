using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Ctrack.Tests;

/// <summary>
/// Stands in for Docker on a socket of its own. It ignores the filters it is asked with, so that a test sees whether the gate
/// checks the answer itself, and every container has a password in its environment.
/// </summary>
public sealed class FakeDocker : IAsyncDisposable
{
    public const string Password = "the-database-password";
    public sealed record Container(string Id, string Service, string Project = "ctrack", string OneOff = "False", string Status = "running", bool Tty = false);

    private readonly WebApplication _app;
    public string Socket { get; } = Path.Combine(Path.GetTempPath(), $"fd-{Guid.NewGuid().ToString("N")[..10]}.sock");
    public List<Container> Containers { get; } = [];
    /// <summary>What a container has logged, as Docker sends it.</summary>
    public Dictionary<string, byte[]> Logs { get; } = [];
    /// <summary>Every request, as "GET /containers/json?…".</summary>
    public List<string> Requests { get; } = [];

    public static string Id(char c) => new(c, 64);

    public FakeDocker()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.ListenUnixSocket(Socket));
        _app = builder.Build();
        _app.Run(async ctx =>
        {
            lock (Requests) Requests.Add($"{ctx.Request.Method} {ctx.Request.Path}{ctx.Request.QueryString}");
            var path = ctx.Request.Path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (path is ["containers", "json"])
            {
                await ctx.Response.WriteAsync(JsonSerializer.Serialize(Containers.Select(c => new
                {
                    c.Id, Names = new[] { $"/{c.Project}-{c.Service}-1" }, Image = "x", State = c.Status,
                    Labels = new Dictionary<string, string>
                    {
                        ["com.docker.compose.project"] = c.Project, ["com.docker.compose.service"] = c.Service, ["com.docker.compose.oneoff"] = c.OneOff,
                    },
                })));
                return;
            }
            if (path is not ["containers", var id, var what] || Containers.Find(x => x.Id == id) is not { } found) { ctx.Response.StatusCode = 404; return; }
            switch (what)
            {
                case "json":
                    await ctx.Response.WriteAsync(JsonSerializer.Serialize(new
                    {
                        found.Id, RestartCount = 2,
                        State = new { Status = found.Status, StartedAt = "2026-12-23T08:00:00.123456789Z", FinishedAt = "0001-01-01T00:00:00Z", ExitCode = 0, Health = new { Status = "healthy" } },
                        Config = new { Image = $"ghcr.io/someone/ctrack-{found.Service}:1a2b3c", found.Tty, Env = new[] { $"ConnectionStrings__App=Password={Password}" } },
                        Mounts = new[] { new { Source = "/opt/ctrack/secret-folder" } },
                    }));
                    break;
                case "logs":
                    await ctx.Response.Body.WriteAsync(Logs.GetValueOrDefault(id) ?? []);
                    break;
                case "restart" when ctx.Request.Method == "POST":
                    ctx.Response.StatusCode = 204;
                    break;
                case "start" or "stop" when ctx.Request.Method == "POST":
                    var next = what == "start" ? "running" : "exited";
                    ctx.Response.StatusCode = found.Status == next ? 304 : 204;
                    Containers[Containers.IndexOf(found)] = found with { Status = next };
                    break;
                default:
                    ctx.Response.StatusCode = 404;
                    break;
            }
        });
    }

    public static async Task<FakeDocker> StartAsync(params Container[] containers)
    {
        var docker = new FakeDocker();
        docker.Containers.AddRange(containers);
        await docker._app.StartAsync();
        return docker;
    }

    public bool Asked(string start) { lock (Requests) return Requests.Exists(r => r.StartsWith(start, StringComparison.Ordinal)); }

    /// <summary>One frame of Docker's log format: 1 is stdout, 2 is stderr.</summary>
    public static byte[] Frame(string text, byte stream = 1)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var frame = new byte[8 + bytes.Length];
        frame[0] = stream;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4), (uint)bytes.Length);
        bytes.CopyTo(frame, 8);
        return frame;
    }

    /// <summary>A frame per line, one second apart, the last one now.</summary>
    public static byte[] Lines(params string[] lines) =>
        [.. lines.SelectMany((l, i) => Frame($"{DateTime.UtcNow.AddSeconds(i + 1 - lines.Length):yyyy-MM-ddTHH:mm:ss.fffffff}00Z {l}\n"))];

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        File.Delete(Socket);
    }
}
