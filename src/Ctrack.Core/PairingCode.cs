using System.Security.Cryptography;
using System.Text;

namespace Ctrack.Core;

/// <summary>One-time codes that connect a program to Talerino, like ABCD-2345. Only their hash is stored.</summary>
public static class PairingCode
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // no 0/O, 1/I

    public static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    public static string Normalize(string code) => new(code.ToUpperInvariant().Where(ch => Alphabet.Contains(ch)).ToArray());

    public static string New()
    {
        var chars = Enumerable.Range(0, 8).Select(_ => Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]).ToArray();
        return new string(chars, 0, 4) + "-" + new string(chars, 4, 4);
    }
}

public static class BackupFolder
{
    /// <summary>An absolute Windows path (C:\x or \\nas\x) or Linux path, without ".." and control characters.</summary>
    public static bool IsValid(string path)
    {
        if (path.Length is 0 or > 400 || path.Any(char.IsControl) || path.Split('/', '\\').Contains("..")) return false;
        var drive = path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/';
        return drive || path.StartsWith(@"\\", StringComparison.Ordinal) && path.Length > 4 || path[0] == '/' && !path.StartsWith("//", StringComparison.Ordinal);
    }
}
