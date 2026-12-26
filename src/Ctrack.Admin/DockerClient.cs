using System.Net;
using System.Text.Json;

namespace Ctrack.Admin;

/// <summary>One of Talerino's own containers, as the gate describes it.</summary>
public sealed record ServiceRow(string Service, string State, string? Health, DateTimeOffset? Since, int ExitCode, int Restarts, string Image, bool CanRestart);
public sealed record LogRow(DateTimeOffset At, string Service, string Level, string Text);
public sealed record LogRows(List<LogRow> Entries, bool Cut);

/// <summary>The gate could not do what was asked; the message is for the page.</summary>
public sealed class DockerGateException(string message) : Exception(message);

/// <summary>
/// Asks the Docker gate (src/Ctrack.DockerGate), the only service that can reach Docker. This console has no other way to it.
/// Without the gate (older stack files, development) the pages say so and the rest of the console works.
/// </summary>
public sealed class DockerClient(IHttpClientFactory clients, IConfiguration config)
{
    public const string ClientName = "docker-gate";
    private const long MaxAnswer = 32 << 20;

    /// <summary>What each service is for, in the order they are shown.</summary>
    public static readonly IReadOnlyList<(string Service, string Name, string What)> Known =
    [
        ("api", "App", "Processes all requests of the web app."),
        ("worker", "Background work", "Exchange rates, receipts and imports."),
        ("postgres", "Database", "Stores all data."),
        ("backup", "Backup", "Creates the encrypted backups of the server."),
        ("admin", "Admin console", "This console."),
        ("caddy", "Web server", "Public access and the certificate."),
        ("docker-gate", "Docker gate", "Allows this console to monitor and restart the other services."),
        ("migrator", "Database update", "Runs once when a new version is started."),
    ];

    public static string Name(string service) => Known.FirstOrDefault(k => k.Service == service).Name ?? (Plugins.Plugin.All.FirstOrDefault(p => p.Service == service) is { } plugin ? $"Plugin: {plugin.Name.En}" : service);

    public async Task<List<ServiceRow>> ServicesAsync(CancellationToken ct)
    {
        var rows = await SendAsync<List<ServiceRow>>(HttpMethod.Get, "/services", ct) ?? [];
        var order = Known.Select(k => k.Service).ToList();
        return [.. rows.OrderBy(r => order.IndexOf(r.Service) is var i and >= 0 ? i : 99).ThenBy(r => r.Service, StringComparer.Ordinal)];
    }

    public async Task<LogRows> LogsAsync(string? service, DateTimeOffset since, DateTimeOffset? until, string? level, string? text, int limit, CancellationToken ct)
    {
        var url = $"/logs?since={Uri.EscapeDataString(since.ToString("O"))}&limit={limit}"
            + (until is { } u ? $"&until={Uri.EscapeDataString(u.ToString("O"))}" : "")
            + (string.IsNullOrEmpty(service) ? "" : $"&service={Uri.EscapeDataString(service)}")
            + (string.IsNullOrEmpty(level) ? "" : $"&level={Uri.EscapeDataString(level)}")
            + (string.IsNullOrWhiteSpace(text) ? "" : $"&text={Uri.EscapeDataString(text)}");
        return await SendAsync<LogRows>(HttpMethod.Get, url, ct) ?? new LogRows([], false);
    }

    /// <summary>Goes on when the browser has gone.</summary>
    public Task RestartAsync(string service) => SendAsync<object>(HttpMethod.Post, $"/services/{Uri.EscapeDataString(service)}/restart", CancellationToken.None);

    /// <summary>Both are fine when it is so already.</summary>
    public Task StartPluginAsync(string id) => SendAsync<object>(HttpMethod.Post, $"/plugins/{Uri.EscapeDataString(id)}/start", CancellationToken.None);
    public Task StopPluginAsync(string id) => SendAsync<object>(HttpMethod.Post, $"/plugins/{Uri.EscapeDataString(id)}/stop", CancellationToken.None);

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, CancellationToken ct) where T : class
    {
        if (!Uri.TryCreate(config["Docker:Gate"], UriKind.Absolute, out var gate))
            throw new DockerGateException("This function is not available because the Docker gate is missing. It is included in the latest stack file (docs/operations.md). All other functions of the console are available.");
        try
        {
            using var client = clients.CreateClient(ClientName);
            client.MaxResponseContentBufferSize = MaxAnswer;
            using var request = new HttpRequestMessage(method, new Uri(gate, path));
            using var response = await client.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
                return response.StatusCode == HttpStatusCode.OK ? await response.Content.ReadFromJsonAsync<T>(ct) : null;
            throw new DockerGateException(response.StatusCode switch
            {
                HttpStatusCode.NotFound => "This service does not exist on this server. It is installed with a release (docs/deployment.md).",
                HttpStatusCode.Forbidden => "This service cannot be restarted from here.",
                HttpStatusCode.GatewayTimeout => "The request timed out. For logs, select a single service or a shorter period.",
                _ => "The Docker gate is running, but it cannot reach Docker (docs/operations.md).",
            });
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new DockerGateException("The Docker gate does not respond, so services and logs are not available. All other functions of the console are available (docs/operations.md).");
        }
    }
}
