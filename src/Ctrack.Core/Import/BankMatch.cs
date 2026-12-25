namespace Ctrack.Core.Import;

/// <summary>One row of a statement or a table, seen from the account it is for.</summary>
public sealed record MatchRow(int N, Guid Account, string Ref, DateOnly On, long Minor, string? Name, string? Iban);

/// <param name="Entry">The entry that has this reference; null: it was deleted here since.</param>
public sealed record KnownRef(Guid Account, string Ref, Guid? Entry);

/// <summary>An entry as one account sees it: money that left is negative.</summary>
public sealed record Candidate(Guid Entry, Guid Account, DateOnly On, long Minor, string? Name, string Kind, bool Mine);

/// <summary>What to do with a row: there (it has been imported), deleted (it was, and the entry is gone), same (an entry says the same), other-side (it is on
/// the other account as a payment, so together they are a transfer), new.</summary>
/// <param name="Clear">Nothing speaks against it; the app proposes it to the person who looks at the rows.</param>
/// <param name="Sure">Something speaks for it: both say with whom, and it is the same. Only then may it be done with nobody looking.</param>
public sealed record Found(int N, string Status, bool Clear, Guid? Entry = null, Guid? Other = null, bool Sure = false);

/// <summary>
/// Which rows are in the ledger already. The one place for this: files people import and a bank connection use the same.
/// </summary>
public static class BankMatch
{
    /// <summary>How many days apart the shop's day and the bank's may lie.</summary>
    public const int Days = 5;
    private const int ClearDays = 3;

    /// <param name="candidates">The entries of the rows' accounts and of the person's others, from <see cref="Days"/> before to after.</param>
    /// <param name="ibans">Account numbers known to be the person's own.</param>
    /// <param name="takenBefore">Entries that stand for another line of the same source already, read earlier: its next equal payment is another one.</param>
    public static List<Found> Find(IReadOnlyList<MatchRow> rows, IReadOnlyList<KnownRef> known, IReadOnlyList<Candidate> candidates, IReadOnlyDictionary<string, Guid> ibans, IReadOnlySet<Guid>? takenBefore = null)
    {
        var refs = known.ToDictionary(k => (k.Account, k.Ref), k => k.Entry);
        var inFile = rows.Select(r => (r.Account, r.Ref)).ToHashSet();
        // Entries another row of this file stands for are taken; one that was imported from another kind of file can be meant again, but only on the very day.
        var taken = known.Where(k => k.Entry is not null && inFile.Contains((k.Account, k.Ref))).Select(k => (k.Account, k.Entry!.Value)).ToHashSet();
        var imported = known.Where(k => k.Entry is not null).Select(k => (k.Account, k.Entry!.Value)).ToHashSet();
        var byAmount = candidates.ToLookup(c => (c.Account, c.Minor));
        var found = new Dictionary<int, Found>();
        var open = new List<MatchRow>();
        foreach (var r in rows)
            if (refs.TryGetValue((r.Account, r.Ref), out var entry)) found[r.N] = entry is null ? new(r.N, "deleted", false) : new(r.N, "there", true, entry);
            else open.Add(r);

        // The nearest day first, over all rows, so that a payment takes the entry of its own day and leaves the one of tomorrow to tomorrow's.
        for (var days = 0; days <= Days; days++)
            foreach (var r in open)
            {
                if (found.ContainsKey(r.N)) continue;
                var fits = byAmount[(r.Account, r.Minor)].Where(c => Apart(c, r) == days && !taken.Contains((c.Account, c.Entry)) && takenBefore?.Contains(c.Entry) != true && (days == 0 || !imported.Contains((c.Account, c.Entry)))).ToList();
                if (fits.Count == 0) continue;
                var best = fits.OrderByDescending(c => SameName(c.Name, r.Name)).ThenBy(c => c.On).First();
                // Clear: near enough, not with somebody else, and no second entry that could be meant as well, unless they are all of the same day and so alike.
                var others = byAmount[(r.Account, r.Minor)].Count(c => c.Entry != best.Entry && Apart(c, r) <= ClearDays && c.On != best.On && !taken.Contains((c.Account, c.Entry)));
                found[r.N] = new(r.N, "same", days <= ClearDays && !OtherName(best.Name, r.Name) && (others == 0 || days == 0 || SameName(best.Name, r.Name)), best.Entry, Sure: SaysTheSame(best.Name, r.Name));
                taken.Add((best.Account, best.Entry));
            }

        // The other half of a transfer: on another own account, the opposite amount, and entered there as a payment.
        var halves = candidates.Where(c => c.Kind != "transfer" && c.Mine).ToLookup(c => c.Minor);
        var used = new HashSet<Guid>();
        foreach (var r in open)
        {
            var other = r.Iban is not null && ibans.TryGetValue(r.Iban, out var own) && own != r.Account ? own : (Guid?)null;
            if (found.ContainsKey(r.N)) continue;
            var half = halves[-r.Minor].Where(c => c.Account != r.Account && (other is null || c.Account == other) && Apart(c, r) <= ClearDays && !used.Contains(c.Entry)).OrderBy(c => Apart(c, r)).FirstOrDefault();
            if (half is not null) { used.Add(half.Entry); found[r.N] = new(r.N, "other-side", other is not null, half.Entry, half.Account); }
            else found[r.N] = new(r.N, "new", true, null, other);
        }
        return [.. rows.Select(r => found[r.N])];
    }

    private static int Apart(Candidate c, MatchRow r) => Math.Abs(c.On.DayNumber - r.On.DayNumber);

    private static bool SameName(string? a, string? b)
    {
        if (a is null || b is null) return false;
        var (x, y) = (FileText.Key(a), FileText.Key(b));
        return x.Length >= 3 && y.Length >= 3 && (x.Contains(y, StringComparison.Ordinal) || y.Contains(x, StringComparison.Ordinal) || First(a) is { Length: >= 4 } first && first == First(b));
    }

    /// <summary>Banks add a place or a number behind the name, people a word of their own.</summary>
    private static string First(string name) => FileText.Key(name.Trim().Split([' ', ',', '.', '*', '-', '/'], 2)[0]);

    /// <summary>Every word of the shorter name is in the other: "Lipa" and "LIPA 0042 LJUBLJANA", but neither "Kmetija Novak" and "Kmetija Kos" nor "Bar" and "Barvarna".</summary>
    private static bool SaysTheSame(string? a, string? b)
    {
        if (a is null || b is null) return false;
        var (x, y) = (Words(a), Words(b));
        var (few, many) = x.Count <= y.Count ? (x, y) : (y, x);
        return few.Sum(w => w.Length) >= 3 && few.IsSubsetOf(many);
    }

    private static HashSet<string> Words(string name) => [.. name.Split([' ', ',', '.', '*', '-', '/', '\'', '&'], StringSplitOptions.RemoveEmptyEntries).Select(FileText.Key).Where(w => w.Length > 0)];

    /// <summary>Both say with whom, and it isn't the same: two payments can have one amount and one day.</summary>
    private static bool OtherName(string? a, string? b) => a is not null && b is not null && FileText.Key(a).Length >= 3 && FileText.Key(b).Length >= 3 && !SameName(a, b);
}
