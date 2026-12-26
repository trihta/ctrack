using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ctrack.Core;

namespace Ctrack.Api;

/// <summary>
/// The two keys from .env that signing in needs (deploy/ensure-settings.sh makes them):
/// CTRACK_SIGNIN_KEY opens the secrets of the methods and seals second factors; CTRACK_PASSWORD_KEY goes into every hash of a password
/// or code, so that a stolen database alone doesn't let anybody try passwords. Without them Google and Microsoft from .env go on working.
/// </summary>
public sealed class SignInKeys
{
    private const int NonceSize = 12, TagSize = 16, FingerprintSize = 4;
    private readonly ECDiffieHellman? _private;
    private readonly byte[]? _factorKey;
    private readonly List<(string Id, byte[] Key)> _passwordKeys = [];

    public SignInKeys(IConfiguration config, ILogger<SignInKeys> log)
    {
        if (config["Auth:SignInKey"] is { Length: > 0 } key)
        {
            try
            {
                _private = SealedBox.ReadPrivate(key);
                var d = _private.ExportParameters(true).D!;
                _factorKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, d, 32, info: "ctrack second factor"u8.ToArray());
                CryptographicOperations.ZeroMemory(d);
            }
            catch (Exception e) when (e is CryptographicException or FormatException) { log.LogError("CTRACK_SIGNIN_KEY in .env cannot be used"); }
        }
        // One key, or "<old>,<new>" after a change: the last one is used for what is new, the others until a password is typed again.
        foreach (var part in SignIn.Split(config["Auth:PasswordKey"]))
        {
            var bytes = new byte[part.Length];
            if (Convert.TryFromBase64String(part, bytes, out var length) && length >= 32) _passwordKeys.Add((Fingerprint(bytes[..length]), bytes[..length]));
            else log.LogError("CTRACK_PASSWORD_KEY in .env cannot be used");
        }
    }

    /// <summary>Stands with everything a key has made, so that another key is recognised and said, and not taken for a wrong password.</summary>
    private static string Fingerprint(byte[] key) => Convert.ToHexStringLower(HMACSHA256.HashData(key, "ctrack key fingerprint"u8)[..FingerprintSize]);

    public bool CanOpen => _private is not null;
    /// <summary>Local accounts need both keys.</summary>
    public bool CanKeepPasswords => _factorKey is not null && _passwordKeys.Count > 0;
    public string NewestPasswordKey => _passwordKeys[^1].Id;
    public bool HasPasswordKey(string id) => _passwordKeys.Any(k => k.Id == id);

    public string Open(byte[] sealed_, string purpose) => SealedBox.Open(_private ?? throw new SealBrokenException("no key"), sealed_, purpose);

    /// <summary>A password as Argon2 gets it. Null: made with a key this server doesn't have (any more).</summary>
    public byte[]? Pepper(string id, string password) =>
        _passwordKeys.Find(k => k.Id == id).Key is { } key ? HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(password)) : null;

    /// <summary>A recovery code's hash, with the newest key first, then with the older ones.</summary>
    public byte[][] CodeHashes(Guid user, string code) => [.. Enumerable.Reverse(_passwordKeys).Select(k => HMACSHA256.HashData(k.Key, Encoding.UTF8.GetBytes($"recovery\n{user}\n{code}")))];

    /// <summary>What a try is counted under; nobody can read an address or a network from it.</summary>
    public byte[] TryKey(string what) => HMACSHA256.HashData(_passwordKeys.LastOrDefault().Key ?? [], Encoding.UTF8.GetBytes("try\n" + what));

    /// <summary>The secret of somebody's second factor, bound to the person: the key's fingerprint, nonce, sealed secret, tag.</summary>
    public byte[] SealFactor(Guid user, byte[] secret)
    {
        var box = new byte[FingerprintSize + NonceSize + secret.Length + TagSize];
        Convert.FromHexString(Fingerprint(_factorKey!)).CopyTo(box, 0);
        var rest = box.AsSpan(FingerprintSize);
        RandomNumberGenerator.Fill(rest[..NonceSize]);
        using var aes = new AesGcm(_factorKey!, TagSize);
        aes.Encrypt(rest[..NonceSize], secret, rest.Slice(NonceSize, secret.Length), rest[(NonceSize + secret.Length)..], user.ToByteArray());
        return box;
    }

    /// <exception cref="WrongKeyException">It was sealed with another key than this server has now.</exception>
    public byte[] OpenFactor(Guid user, byte[] box)
    {
        if (!box.AsSpan(0, FingerprintSize).SequenceEqual(Convert.FromHexString(Fingerprint(_factorKey!)))) throw new WrongKeyException();
        var rest = box.AsSpan(FingerprintSize);
        var secret = new byte[rest.Length - NonceSize - TagSize];
        using var aes = new AesGcm(_factorKey!, TagSize);
        aes.Decrypt(rest[..NonceSize], rest.Slice(NonceSize, secret.Length), rest[(NonceSize + secret.Length)..], secret, user.ToByteArray());
        return secret;
    }
}

/// <summary>What is stored was made with a key that isn't in .env any more. Nobody typed anything wrong.</summary>
public sealed class WrongKeyException : Exception;

/// <summary>Codes from an authenticator app (RFC 6238: SHA-1, 6 digits, 30 seconds), and recovery codes.</summary>
public static class OneTimeCode
{
    private const string Base32 = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // no 0/O, 1/I
    private const int RecoveryLength = 16; // 80 bits
    public const int RecoveryCodes = 10;

    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(20);

    public static string ToBase32(ReadOnlySpan<byte> bytes)
    {
        var text = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            for (bits += 8; bits >= 5; bits -= 5) text.Append(Base32[(buffer >> (bits - 5)) & 31]);
            buffer &= (1 << bits) - 1;
        }
        if (bits > 0) text.Append(Base32[(buffer << (5 - bits)) & 31]);
        return text.ToString();
    }

    public static string Address(byte[] secret, string account, string site) =>
        $"otpauth://totp/{Uri.EscapeDataString($"Talerino ({site})")}:{Uri.EscapeDataString(account)}?secret={ToBase32(secret)}&issuer={Uri.EscapeDataString($"Talerino ({site})")}&digits=6&period=30";

    public static string At(byte[] secret, long step)
    {
        Span<byte> message = stackalloc byte[8], hash = stackalloc byte[20];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(message, step);
#pragma warning disable CA5350 // the standard and the apps want SHA-1; as a keyed hash it is good
        HMACSHA1.HashData(secret, message, hash);
#pragma warning restore CA5350
        var offset = hash[19] & 0x0F;
        var number = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(hash[offset..]) & 0x7FFFFFFF;
        return (number % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    /// <summary>The 30 seconds the code belongs to: now, or one before or after. Null: it is wrong.</summary>
    public static long? Step(byte[] secret, string code, DateTimeOffset now)
    {
        if (code.Length != 6 || !code.All(char.IsAsciiDigit)) return null;
        long? found = null;
        var step = now.ToUnixTimeSeconds() / 30;
        foreach (var s in new[] { step - 1, step, step + 1 })
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(At(secret, s)), Encoding.ASCII.GetBytes(code))) found = s;
        return found;
    }

    /// <summary>Digits only, as people copy them: "123 456".</summary>
    public static string Digits(string? code) => new((code ?? "").Where(ch => !char.IsWhiteSpace(ch) && ch != '-').ToArray());

    public static string NewRecovery()
    {
        var chars = Enumerable.Range(0, RecoveryLength).Select(_ => Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]).ToArray();
        return string.Join('-', chars.Chunk(4).Select(c => new string(c)));
    }

    /// <summary>As it was given out, however it is typed; empty when it can't be one.</summary>
    public static string Recovery(string? typed)
    {
        if (typed is null or { Length: > 100 }) return "";
        var code = new string(typed.ToUpperInvariant().Where(ch => Alphabet.Contains(ch)).ToArray());
        return code.Length == RecoveryLength ? code : "";
    }
}
