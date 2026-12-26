namespace Ctrack.BackupAgent;

/// <summary>What is set in Talerino for this computer. Weekday: 1 = Monday. At: this computer's own time.</summary>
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
        if (Asked(s, state)) return true; // also while paused
        if (s.Paused) return false;
        return state.LastGood is not { } last || last > now.AddDays(1) || state.Folder != s.Folder || last < LatestPlanned(s, now);
    }

    /// <summary>Someone pressed "Back up now" since the last time it was answered.</summary>
    public static bool Asked(BackupSettings s, BackupState state) =>
        s.RequestedAt is { } asked && (state.HandledRequest is not { } handled || asked > handled);
}

/// <summary>
/// Which copies are kept. The numbers come from the server; what is kept regardless of them is decided here, so that a server
/// that was taken over can't push out the good copies by asking for new, worthless ones: the newest three, the last one of each of
/// the past seven days, and the last one of each of the past three months.
/// </summary>
public static class Retention
{
    public const int AtLeast = 3, Days = 7, Months = 3;

    /// <param name="copies">Name and time of this program's own finished copies.</param>
    /// <param name="saved">The copy just made: never deleted, whatever the clock says.</param>
    /// <returns>Those to delete. Copies from the future (a clock that was wrong) are kept and don't count.</returns>
    public static IReadOnlyList<string> ToDelete(IEnumerable<(string Name, DateTime At)> copies, int keepLast, int keepMonths, DateTime now, string? saved = null)
    {
        var newestFirst = copies.Where(c => c.At <= now.AddDays(1)).OrderByDescending(c => c.At).ThenByDescending(c => c.Name, StringComparer.Ordinal).ToList();
        var keep = newestFirst.Take(Math.Max(AtLeast, keepLast)).Select(c => c.Name).ToHashSet();
        foreach (var day in newestFirst.Where(c => c.At.Date > now.Date.AddDays(-Days)).GroupBy(c => c.At.Date)) keep.Add(day.First().Name);
        // The last copy of each month, for this month and those before it.
        var from = new DateTime(now.Year, now.Month, 1).AddMonths(-Math.Clamp(keepMonths, Months, 1200));
        foreach (var month in newestFirst.Where(c => c.At >= from).GroupBy(c => (c.At.Year, c.At.Month))) keep.Add(month.First().Name);
        return [.. newestFirst.Select(c => c.Name).Where(name => name != saved && !keep.Contains(name))];
    }
}
