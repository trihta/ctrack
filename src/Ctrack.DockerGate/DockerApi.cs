using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ctrack.DockerGate;

/// <summary>What the console may know about a container. Never its settings: they hold every password of the server.</summary>
public sealed record ServiceInfo(string Service, string State, string? Health, DateTimeOffset? Since, int ExitCode, int Restarts, string Image, bool CanRestart);
/// <param name="Service">Null: all of them.</param>
/// <param name="Level">"error": only errors. "warning": warnings too. Anything else: everything.</param>
public sealed record LogQuery(string? Service, DateTimeOffset? Since, DateTimeOffset? Until, string? Level, string? Text, int Limit);
/// <param name="Cut">There is more in this period than was looked through or is shown.</param>
public sealed record LogPage(IReadOnlyList<LogEntry> Entries, bool Cut);
public enum RestartResult { Done, Started, NotAllowed, NotFound }

/// <summary>
/// Talks to Docker over its socket. Callers name a service ("api"); the container's id always comes from Docker's own list of
/// this compose project, so nothing a caller sends becomes part of an address.
/// </summary>
public sealed partial class DockerApi : IDisposable
{
    /// <summary>Not caddy (it is the way in), not the gate itself, not the migrator (it runs once, before the others).</summary>
    public static readonly IReadOnlySet<string> Restartable = new HashSet<string>(StringComparer.Ordinal) { "api", "worker", "backup", "postgres", "admin" };

    private const int MaxLines = 5000;                      // looked through per service
    private const long MaxBytes = 32L << 20;                // read per service
    private const int StopSeconds = 30;                     // how long a service may take to stop by itself
    private static readonly TimeSpan ReadTime = TimeSpan.FromSeconds(20);

    private readonly HttpClient _http;
    private readonly string _project;
    private readonly ILogger<DockerApi> _log;
    private readonly SemaphoreSlim _readers = new(2);       // reading logs is the one expensive thing here

    // Only what is used is read from Docker's answers; the environment, mounts and the rest are never kept.
    private sealed record ListItem(string Id, Dictionary<string, string>? Labels);
    private sealed record Details(int RestartCount, DetailState State, DetailConfig Config);
    private sealed record DetailState(string Status, string? StartedAt, string? FinishedAt, int ExitCode, DetailHealth? Health);
    private sealed record DetailHealth(string? Status);
    private sealed record DetailConfig(string? Image, bool Tty);
    private sealed record Container(string Id, string Service, Details Details);

    public DockerApi(string socketPath, string project, ILogger<DockerApi> log)
    {
        _project = project;
        _log = log;
        _http = new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
        })
        { BaseAddress = new Uri("http://docker"), Timeout = Timeout.InfiniteTimeSpan };
    }

    public void Dispose()
    {
        _http.Dispose();
        _readers.Dispose();
    }

    [GeneratedRegex("^[0-9a-f]{12,64}$")]
    private static partial Regex ContainerId();

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,62}$")]
    private static partial Regex ServiceName();

    public async Task<List<ServiceInfo>> ServicesAsync(CancellationToken ct)
    {
        using var time = Limit(ct);
        return [.. (await ContainersAsync(time.Token)).Select(c => new ServiceInfo(c.Service, c.Details.State.Status, c.Details.State.Health?.Status,
            LogText.Time(c.Details.State.Status == "running" ? c.Details.State.StartedAt : c.Details.State.FinishedAt),
            c.Details.State.ExitCode, c.Details.RestartCount, ShortImage(c.Details.Config.Image), Restartable.Contains(c.Service)))];
    }

    /// <summary>Newest first. Null: no such service.</summary>
    public async Task<LogPage?> LogsAsync(LogQuery query, CancellationToken ct)
    {
        using var time = Limit(ct);
        await _readers.WaitAsync(time.Token);
        try
        {
            var containers = await ContainersAsync(time.Token);
            if (query.Service is not null) containers.RemoveAll(c => c.Service != query.Service);
            if (query.Service is not null && containers.Count == 0) return null;
            var found = new List<LogEntry>();
            var cut = false;
            foreach (var c in containers)
            {
                var (lines, more) = await LinesAsync(c, query, time.Token);
                var entries = LogText.Entries(c.Service, lines).Where(e => Matches(e, query)).ToList();
                cut |= more || entries.Count > query.Limit;
                found.AddRange(entries.TakeLast(query.Limit));
            }
            cut |= found.Count > query.Limit;
            // Lines of the same moment stay in their order: reversed first, then sorted (which keeps equals as they are).
            found.Reverse();
            return new LogPage([.. found.OrderByDescending(e => e.At).Take(query.Limit)], cut);
        }
        finally { _readers.Release(); }
    }

    /// <summary>
    /// Goes on when the caller has gone: a restart must not stop halfway. The console itself gets its answer first, or it would
    /// be stopped in the middle of its own request.
    /// </summary>
    public async Task<RestartResult> RestartAsync(string service)
    {
        if (!Restartable.Contains(service)) return RestartResult.NotAllowed;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(StopSeconds + 25));
        var container = (await ContainersAsync(time.Token)).Find(c => c.Service == service);
        if (container is null) return RestartResult.NotFound;
        if (service != "admin")
        {
            await RestartAsync(container, time.Token);
            return RestartResult.Done;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1));
                using var later = new CancellationTokenSource(TimeSpan.FromSeconds(StopSeconds + 25));
                await RestartAsync(container, later.Token);
            }
            catch (Exception e) { _log.LogError("Restarting {Service} failed: {Kind}", service, e.GetType().Name); }
        });
        return RestartResult.Started;
    }

    private async Task RestartAsync(Container container, CancellationToken ct)
    {
        _log.LogWarning("Restarting {Service}", container.Service);
        using var response = await _http.PostAsync($"/containers/{container.Id}/restart?t={StopSeconds}", null, ct);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Starts or stops a plugin's container, which the stack file has made. The gate can't make one: that would be the right to everything on
    /// the server. Only services called plugin-… count, so nothing else of Talerino can be stopped this way.
    /// </summary>
    public async Task<RestartResult> SwitchPluginAsync(string id, bool on)
    {
        if (!PluginId().IsMatch(id)) return RestartResult.NotAllowed;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(StopSeconds + 25));
        if ((await ContainersAsync(time.Token)).Find(c => c.Service == "plugin-" + id) is not { } container) return RestartResult.NotFound;
        _log.LogWarning("{What} {Service}", on ? "Starting" : "Stopping", container.Service);
        using var response = await _http.PostAsync($"/containers/{container.Id}/{(on ? "start" : $"stop?t={StopSeconds}")}", null, time.Token);
        if (response.StatusCode != System.Net.HttpStatusCode.NotModified) response.EnsureSuccessStatusCode(); // 304: it is so already
        return RestartResult.Done;
    }

    [GeneratedRegex("^[a-z][a-z0-9]{1,29}$")]
    private static partial Regex PluginId();

    private static CancellationTokenSource Limit(CancellationToken ct)
    {
        var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        time.CancelAfter(ReadTime);
        return time;
    }

    /// <summary>One container per service of this project, by name. Docker filters by label, and the answer is checked again here.</summary>
    private async Task<List<Container>> ContainersAsync(CancellationToken ct)
    {
        var filter = JsonSerializer.Serialize(new { label = new[] { $"com.docker.compose.project={_project}", "com.docker.compose.oneoff=False" } });
        var list = await _http.GetFromJsonAsync<List<ListItem>>($"/containers/json?all=true&filters={Uri.EscapeDataString(filter)}", JsonSerializerOptions.Default, ct) ?? [];
        var containers = new List<Container>();
        foreach (var item in list)
        {
            if (item.Labels is not { } labels || labels.GetValueOrDefault("com.docker.compose.project") != _project) continue;
            // "docker compose run" makes one-off containers; creating an admin prints the authenticator's secret in one.
            if (!string.Equals(labels.GetValueOrDefault("com.docker.compose.oneoff"), "False", StringComparison.OrdinalIgnoreCase)) continue;
            if (labels.GetValueOrDefault("com.docker.compose.service") is not { } service || !ServiceName().IsMatch(service) || !ContainerId().IsMatch(item.Id)) continue;
            using var response = await _http.GetAsync($"/containers/{item.Id}/json", ct);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) continue;    // gone meanwhile: a new version is starting
            response.EnsureSuccessStatusCode();
            if (await response.Content.ReadFromJsonAsync<Details>(JsonSerializerOptions.Default, ct) is { State: not null, Config: not null } details)
                containers.Add(new Container(item.Id, service, details));
        }
        return [.. containers.GroupBy(c => c.Service).Select(g => g.OrderByDescending(c => c.Details.State.Status == "running").First()).OrderBy(c => c.Service, StringComparer.Ordinal)];
    }

    /// <summary>The newest lines of the period. Fewer of them when there are too many bytes.</summary>
    private async Task<(IReadOnlyCollection<LogLine> Lines, bool Cut)> LinesAsync(Container container, LogQuery query, CancellationToken ct)
    {
        // "The last lines" counts from now, also for a period that ended long ago; then the period itself has to be read.
        int?[] attempts = query.Until is null ? [MaxLines, MaxLines / 10, MaxLines / 100] : [null];
        var lines = new Queue<LogLine>();
        foreach (var tail in attempts)
        {
            lines.Clear();
            var read = 0L;
            var url = $"/containers/{container.Id}/logs?stdout=true&stderr=true&timestamps=true&tail={tail?.ToString() ?? "all"}"
                + (query.Since is { } since ? $"&since={since.ToUnixTimeSeconds()}" : "") + (query.Until is { } until ? $"&until={until.ToUnixTimeSeconds()}" : "");
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var complete = await DockerLogStream.ReadAsync(stream, container.Details.Config.Tty, MaxBytes, text =>
            {
                if (LogText.Line(text) is not { } line || (query.Since is { } from && line.At < from) || (query.Until is { } to && line.At > to)) return;
                read++;
                lines.Enqueue(line);
                if (lines.Count > MaxLines) lines.Dequeue();
            }, ct);
            if (complete || tail is null) return (lines, !complete || read >= (tail ?? MaxLines));
        }
        return (lines, true);
    }

    private static bool Matches(LogEntry e, LogQuery q) =>
        (q.Level switch { "error" => e.Level == "error", "warning" => e.Level is "error" or "warning", _ => true })
        && (string.IsNullOrWhiteSpace(q.Text) || e.Text.Contains(q.Text.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>"ghcr.io/someone/ctrack-api:1a2b3c" as "ctrack-api:1a2b3c".</summary>
    private static string ShortImage(string? image) => image is null ? "" : image[(image.LastIndexOf('/') + 1)..];
}
