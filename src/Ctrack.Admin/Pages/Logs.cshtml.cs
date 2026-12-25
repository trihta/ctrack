using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Ctrack.Admin.Pages;

/// <summary>What the services have written down. The gate has taken out what could be somebody's before it arrives here.</summary>
public class LogsModel(DockerClient docker) : PageModel
{
    public static readonly (string Id, string Name)[] Ranges = [("15m", "Last 15 minutes"), ("1h", "Last hour"), ("24h", "Last 24 hours"), ("custom", "From and to")];
    public static readonly (string Id, string Name)[] Levels = [("", "Everything"), ("warning", "Warnings and errors"), ("error", "Errors only")];
    public static readonly int[] Limits = [100, 200, 500, 1000];
    private const int RefreshSeconds = 10;
    /// <summary>Ten minutes. Without an end an open page would keep the console signed in for good.</summary>
    private const int Refreshes = 60;

    [BindProperty(SupportsGet = true)] public string? Service { get; set; }
    [BindProperty(SupportsGet = true)] public string? Level { get; set; }
    [BindProperty(SupportsGet = true)] public string? Range { get; set; }
    [BindProperty(SupportsGet = true)] public DateTime? From { get; set; }
    [BindProperty(SupportsGet = true)] public DateTime? To { get; set; }
    [BindProperty(SupportsGet = true)] public string? Text { get; set; }
    [BindProperty(SupportsGet = true)] public int Limit { get; set; } = 200;
    [BindProperty(SupportsGet = true)] public bool Auto { get; set; }
    /// <summary>How many times the page still reloads itself.</summary>
    [BindProperty(SupportsGet = true)] public int? Left { get; set; }

    public List<LogRow> Entries { get; private set; } = [];
    public bool Cut { get; private set; }
    public string? Problem { get; private set; }
    public bool Stopped => Auto && Left == 0;

    public async Task OnGetAsync(CancellationToken ct)
    {
        if (DockerClient.Known.All(k => k.Service != Service)) Service = null;
        if (Levels.All(l => l.Id != Level)) Level = "";
        if (Ranges.All(r => r.Id != Range)) Range = "1h";
        if (!Limits.Contains(Limit)) Limit = 200;
        if (Text is { Length: > 100 }) Text = Text[..100];
        Left = Auto ? Math.Clamp(Left ?? Refreshes, 0, Refreshes) : null;

        var now = DateTimeOffset.UtcNow;
        var since = now.AddMinutes(Range switch { "15m" => -15, "24h" => -24 * 60, _ => -60 });
        DateTimeOffset? until = null;
        if (Range == "custom")
        {
            if (From is not { } from || To is not { } to || from >= to || from.Year < 2000 || to.Year > 2100)
            {
                Problem = "Enter a start and an end time in UTC.";
                return;
            }
            since = new DateTimeOffset(DateTime.SpecifyKind(from, DateTimeKind.Utc));
            until = new DateTimeOffset(DateTime.SpecifyKind(to, DateTimeKind.Utc));
        }
        if (Auto && Left > 0)
            ViewData["Refresh"] = $"{RefreshSeconds};url={Url.Page("/Logs", null, new { Service, Level, Range, From = Local(From), To = Local(To), Text, Limit, Auto = "true", Left = Left - 1 })}";
        try { (Entries, Cut) = await docker.LogsAsync(Service, since, until, Level, Text, Limit, ct); }
        catch (DockerGateException e) { Problem = e.Message; }
    }

    public static string? Local(DateTime? time) => time?.ToString("yyyy-MM-ddTHH:mm");
}
