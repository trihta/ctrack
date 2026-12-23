using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace Ctrack.Api;

/// <summary>More people are signing in than this server can calculate at once.</summary>
public sealed class TooBusyException : Exception;

/// <summary>
/// Hashes of passwords: HMAC with the server's key, then Argon2id with a salt of its own. The parameters and the key's number stand
/// with the hash, so they can be raised: at the next sign-in the password is hashed anew.
/// 32 MB each and two at once: 64 MB on a server that may have only 1 GB. More wait, and beyond that people are told to try again.
/// </summary>
public sealed class Passwords(SignInKeys keys, ILogger<Passwords> log)
{
    public const int MemoryKb = 32 * 1024, Rounds = 3, Lanes = 1;
    public const int AtOnce = 2, Waiting = 20;
    private const int SaltSize = 16, HashSize = 32;
    private readonly SemaphoreSlim _slots = new(AtOnce, AtOnce);
    private int _asking;

    public async Task<string> HashAsync(string password, CancellationToken ct)
    {
        var (salt, number) = (RandomNumberGenerator.GetBytes(SaltSize), keys.NewestPasswordKey);
        var hash = await CalculateAsync(keys.Pepper(number, password)!, salt, MemoryKb, Rounds, Lanes, HashSize, ct);
        return string.Create(CultureInfo.InvariantCulture, $"argon2id$k={number}$m={MemoryKb},t={Rounds},p={Lanes}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}");
    }

    /// <summary>
    /// Whether the password is right, and whether its hash should be made anew. Without a hash (nobody has this address) it calculates
    /// just as long and says no, so that the time an answer takes tells nothing.
    /// </summary>
    public async Task<(bool Right, bool Old)> CheckAsync(string? stored, string password, CancellationToken ct)
    {
        var s = Read(stored);
        var pepper = s is null ? null : keys.Pepper(s.Value.Key, password);
        if (s is not null && pepper is null) log.LogError("A password was stored with a key number that isn't in CTRACK_PASSWORD_KEY any more");
        if (s is null || pepper is null)
        {
            await CalculateAsync(keys.Pepper(keys.NewestPasswordKey, password)!, new byte[SaltSize], MemoryKb, Rounds, Lanes, HashSize, ct);
            return (false, false);
        }
        var hash = await CalculateAsync(pepper, s.Value.Salt, s.Value.Memory, s.Value.Rounds, s.Value.Lanes, s.Value.Hash.Length, ct);
        return (CryptographicOperations.FixedTimeEquals(hash, s.Value.Hash), s.Value is not { Memory: MemoryKb, Rounds: Rounds, Lanes: Lanes } || s.Value.Key != keys.NewestPasswordKey);
    }

    private static (int Key, int Memory, int Rounds, int Lanes, byte[] Salt, byte[] Hash)? Read(string? stored)
    {
        if (stored?.Split('$') is not ["argon2id", ['k', '=', .. var key], var cost, var salt, var hash]) return null;
        if (cost.Split(',') is not [['m', '=', .. var m], ['t', '=', .. var t], ['p', '=', .. var p]]) return null;
        var c = CultureInfo.InvariantCulture;
        return (int.Parse(key, c), int.Parse(m, c), int.Parse(t, c), int.Parse(p, c), Convert.FromBase64String(salt), Convert.FromBase64String(hash));
    }

    private async Task<byte[]> CalculateAsync(byte[] secret, byte[] salt, int memory, int rounds, int lanes, int size, CancellationToken ct)
    {
        if (Interlocked.Increment(ref _asking) > AtOnce + Waiting)
        {
            Interlocked.Decrement(ref _asking);
            throw new TooBusyException();
        }
        try
        {
            if (!await _slots.WaitAsync(TimeSpan.FromSeconds(10), ct)) throw new TooBusyException();
            try { return await Task.Run(() => Argon2id(secret, salt, memory, rounds, lanes, size), CancellationToken.None); }
            finally { _slots.Release(); }
        }
        finally { Interlocked.Decrement(ref _asking); }
    }

    public static byte[] Argon2id(byte[] password, byte[] salt, int memoryKb, int rounds, int lanes, int size, byte[]? secret = null, byte[]? data = null)
    {
        using var argon = new Argon2id(password) { Salt = salt, MemorySize = memoryKb, Iterations = rounds, DegreeOfParallelism = lanes, KnownSecret = secret, AssociatedData = data };
        return argon.GetBytes(size);
    }
}

/// <summary>What a password must be: long, not on the list of common ones, and not the person's own name.</summary>
public static class PasswordRules
{
    public const int Least = 12, Most = 128;
    private static readonly Lazy<HashSet<string>> Common = new(() =>
    {
        using var file = new StreamReader(typeof(PasswordRules).Assembly.GetManifestResourceStream("common-passwords.txt") ?? throw new InvalidOperationException("The list of common passwords is missing"));
        var list = new HashSet<string>(50_000, StringComparer.Ordinal);
        while (file.ReadLine() is { } line) list.Add(line);
        return list;
    });

    /// <summary>
    /// What is wrong with it, or null. Characters are counted as people see them typed (code points). The bytes are taken as they come:
    /// the server can't normalise (it runs without ICU), the browser does (NFKC, web/src/signIn.ts).
    /// </summary>
    public static string? Problem(string? password, params ReadOnlySpan<string> own)
    {
        if (password is null || password.Length > 4 * Most || password.EnumerateRunes().Count() is var n && (n < Least || n > Most)) return $"The password needs {Least} to {Most} characters.";
        var small = password.ToLowerInvariant();
        if (Common.Value.Contains(small)) return "Many people use this password, so it is one of the first to be tried. Choose another one.";
        if (small.Contains("ctrack", StringComparison.Ordinal)) return "The password must not contain \"ctrack\".";
        foreach (var text in own)
            foreach (var word in text.ToLowerInvariant().Split([' ', '@', '.', '-', '_', '+', '\''], StringSplitOptions.RemoveEmptyEntries).Append(text.ToLowerInvariant().Split('@')[0]))
                if (word.Length >= 4 && small.Contains(word, StringComparison.Ordinal)) return "The password must not contain your name or your address.";
        return null;
    }

    /// <summary>The address to sign in with, as it is stored. Null: it can't be one.</summary>
    public static string? Address(string? typed)
    {
        var a = (typed ?? "").Trim().ToLowerInvariant();
        return a.Length is >= 3 and <= 320 && a.IndexOf('@') is > 0 and var at && at < a.Length - 1 && !a.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch)) ? a : null;
    }
}
