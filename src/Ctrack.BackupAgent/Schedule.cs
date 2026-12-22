namespace Ctrack.BackupAgent;

/// <summary>What is set in cTrack for this computer. Weekday: 1 = Monday. At: this computer's own time.</summary>
public sealed record BackupSettings(bool System, string? Folder, string Every, int Weekday, int MonthDay, string At, int KeepLast, int KeepMonths,
    bool Paused, DateTimeOffset? RequestedAt);

public static class Schedule
{
    /// <summary>The latest planned time that has come, in this computer's time.</summary>
    public static DateTime LatestPlanned(BackupSettings s, DateTime now)
    {
        var at = TimeOnly.TryParse(s.At, System.Globalization.CultureInfo.InvariantCulture, out var t) ? t : new TimeOnly(3, 0);
        var day = DateOnly.FromDateTime(now);
        if (day.ToDateTime(at) > now) day = day.AddDays(-1);
        if (s.Every == "week")
            while (day.DayOfWeek != (DayOfWeek)(s.Weekday % 7)) day = day.AddDays(-1);
        else if (s.Every == "month")
            while (day.Day != Math.Clamp(s.MonthDay, 1, 28)) day = day.AddDays(-1);
        return day.ToDateTime(at);
    }

    /// <summary>
    /// Whether a copy is needed: none yet, none since the latest planned time (also when the computer was off then), or someone
    /// pressed "Back up now". A clock that went back must not stop backups: a last copy from the future counts as none.
    /// </summary>
    public static bool IsDue(BackupSettings s, BackupState state, DateTime now)
    {
        if (s.Folder is null) return false;
        if (s.RequestedAt is { } asked && (state.HandledRequest is not { } handled || asked > handled)) return true; // also while paused
        if (s.Paused) return false;
        return state.LastGood is not { } last || last > now.AddDays(1) || last < LatestPlanned(s, now);
    }
}

/// <summary>Which copies are kept. Whatever the server says, the newest three stay.</summary>
public static class Retention
{
    public const int AtLeast = 3;

    /// <param name="copies">Name and time of this program's own finished copies.</param>
    /// <returns>Those to delete.</returns>
    public static IReadOnlyList<string> ToDelete(IEnumerable<(string Name, DateTime At)> copies, int keepLast, int keepMonths, DateTime now)
    {
        var newestFirst = copies.OrderByDescending(c => c.At).ThenByDescending(c => c.Name, StringComparer.Ordinal).ToList();
        var keep = newestFirst.Take(Math.Max(AtLeast, keepLast)).Select(c => c.Name).ToHashSet();
        // The last copy of each month, for this month and those before it.
        var from = new DateTime(now.Year, now.Month, 1).AddMonths(-Math.Clamp(keepMonths, 0, 1200));
        if (keepMonths > 0)
            foreach (var month in newestFirst.Where(c => c.At >= from).GroupBy(c => (c.At.Year, c.At.Month))) keep.Add(month.First().Name);
        return [.. newestFirst.Where(c => !keep.Contains(c.Name)).Select(c => c.Name)];
    }
}
