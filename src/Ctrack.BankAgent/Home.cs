using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Ctrack.Banking;

namespace Ctrack.BankAgent;

/// <param name="Token">This computer's secret for Talerino.</param>
/// <param name="Master">With Part: what opens the box with the key (Vault).</param>
public sealed record Pairing(string Server, string Token, byte[] Master, byte[] Part, Guid Box);

/// <summary>
/// The program's folder in the person's own profile: the sealed box with the key (Vault) and pairing.bin, which opens it. On Windows that file
/// is encrypted for this person's Windows account (DPAPI), so neither another account of the computer nor a copy of the disk opens it. On
/// Linux only the person's own user may read the folder; there the disk's encryption is what protects a stolen computer.
/// </summary>
public sealed class Home(string folder)
{
    private const string FileName = "pairing.bin";
    public string Folder => folder;
    public string Boxes => Path.Combine(folder, "box");
    private string File_ => Path.Combine(folder, FileName);

    public static Home OfThisPerson() => new(Environment.GetEnvironmentVariable("CTRACK_BANK_HOME") is { Length: > 0 } other ? other
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "ctrack-bank"));

    public void Open()
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else
        {
            const UnixFileMode mine = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(folder, mine);
            File.SetUnixFileMode(folder, mine);
        }
    }

    public bool Paired => File.Exists(File_);

    /// <summary>Null when there is none. Throws when it can't be opened, which is no reason to make a new one in its place.</summary>
    public Pairing? Load()
    {
        if (!Paired) return null;
        byte[]? plain = null;
        try
        {
            var stored = File.ReadAllBytes(File_);
            plain = OperatingSystem.IsWindows() ? Dpapi.Open(stored) : stored;
            return JsonSerializer.Deserialize<Pairing>(plain) ?? throw new JsonException();
        }
        catch (Exception e) when (e is JsonException or CryptographicException)
        {
            throw new InvalidOperationException($"{File_} cannot be opened by this account. Sign in as the person who paired it, or run `ctrack-bank forget` and pair again.");
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public void Save(Pairing pairing)
    {
        Open();
        var plain = JsonSerializer.SerializeToUtf8Bytes(pairing);
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var file = new FileStream(File_ + ".new", options))
        {
            file.Write(OperatingSystem.IsWindows() ? Dpapi.Seal(plain) : plain);
            file.Flush(flushToDisk: true);
        }
        CryptographicOperations.ZeroMemory(plain);
        File.Move(File_ + ".new", File_, overwrite: true);
    }

    /// <summary>The key and everything that opens it. The logs stay.</summary>
    public void Forget()
    {
        File.Delete(File_);
        if (Directory.Exists(Boxes)) Directory.Delete(Boxes, recursive: true);
    }

    public Vault Vault(Pairing pairing) => new(Boxes, pairing.Master);
}

/// <summary>Windows' own encryption for one account. Called directly, so that this program needs no package.</summary>
[SupportedOSPlatform("windows")]
internal static class Dpapi
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Size; public nint Data; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob plain, string? about, nint entropy, nint reserved, nint prompt, int flags, out Blob result);
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob stored, nint about, nint entropy, nint reserved, nint prompt, int flags, out Blob result);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint memory);

    private const int NoWindows = 1; // never asks anything

    public static byte[] Seal(byte[] plain) => Run(plain, (ref Blob b, out Blob r) => CryptProtectData(ref b, null, 0, 0, 0, NoWindows, out r));
    public static byte[] Open(byte[] stored) => Run(stored, (ref Blob b, out Blob r) => CryptUnprotectData(ref b, 0, 0, 0, 0, NoWindows, out r));

    private delegate bool Work(ref Blob given, out Blob result);

    private static byte[] Run(byte[] bytes, Work work)
    {
        var given = new Blob { Size = bytes.Length, Data = Marshal.AllocHGlobal(Math.Max(1, bytes.Length)) };
        try
        {
            Marshal.Copy(bytes, 0, given.Data, bytes.Length);
            if (!work(ref given, out var result)) throw new CryptographicException(Marshal.GetLastPInvokeError());
            var answer = new byte[result.Size];
            Marshal.Copy(result.Data, answer, 0, answer.Length);
            Wipe(result);
            LocalFree(result.Data);
            return answer;
        }
        finally { Wipe(given); Marshal.FreeHGlobal(given.Data); }
    }

    private static void Wipe(Blob b) { for (var i = 0; i < b.Size; i++) Marshal.WriteByte(b.Data, i, 0); }
}
