using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ctrack.Banking;

/// <summary>A bank account the person has linked. Ref is the bank service's fingerprint of it, which stays the same when access is renewed; Uid doesn't.</summary>
public sealed class LinkedAccount
{
    public string Ref { get; set; } = "";
    public string Uid { get; set; } = "";
    public string Session { get; set; } = "";
    public DateTimeOffset ValidUntil { get; set; }
    public string Bank { get; set; } = "";
    public string Country { get; set; } = "";
    public string Name { get; set; } = "";
    public string Iban { get; set; } = "";
    public string Currency { get; set; } = "";
}

/// <summary>An approval at the bank that was started and hasn't come back yet.</summary>
public sealed class Pending
{
    public string State { get; set; } = "";
    public string Bank { get; set; } = "";
    public string Country { get; set; } = "";
    public DateTimeOffset Until { get; set; }
}

/// <summary>Everything the plugin keeps about one person. Only ever on the disk as a sealed box.</summary>
public sealed class Contents
{
    /// <summary>PKCS#8. Bytes and not text, so that it can be wiped from memory.</summary>
    public byte[] PrivateKey { get; set; } = [];
    public string Certificate { get; set; } = "";
    public string? ApplicationId { get; set; }
    public Pending? Pending { get; set; }
    public List<LinkedAccount> Accounts { get; set; } = [];
}

/// <summary>There is no such box, or this part doesn't open it. Which of the two isn't said.</summary>
public sealed class NoBoxException : Exception;
public sealed class BoxThereException() : Exception("There is such a box already");

/// <summary>
/// The keys to people's banks, one sealed file per person. A file opens only with two things together: the server's bank key, a file that
/// only this container gets, and the person's part, 32 random bytes that only Talerino's database has. So neither a copy of this disk, nor
/// of the database, nor a backup opens anything, and once Talerino deletes the part the file is noise.
/// AES-256-GCM; the key is derived anew for every write (HKDF-SHA256 with a new salt). The file's name is authenticated with it, so one
/// person's file can't be put in the place of another's. docs/bank-plugin.md
/// </summary>
public sealed class Vault
{
    public const int KeySize = 32;
    private const byte Version = 1;
    private const int SaltSize = 32, NonceSize = 12, TagSize = 16, Head = 1 + SaltSize + NonceSize, MostBytes = 4 << 20, MostFiles = 10_000;
    private readonly string _folder;
    private readonly byte[] _master;
    private readonly SemaphoreSlim[] _locks = [.. Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1))];

    public Vault(string folder, byte[] master)
    {
        if (master.Length != KeySize) throw new InvalidOperationException("The bank key is not 32 bytes in base64");
        (_folder, _master) = (folder, master);
        Directory.CreateDirectory(folder);
    }

    public static byte[] ReadKey(string path)
    {
        try { return Convert.FromBase64String(File.ReadAllText(path).Trim()); }
        catch (FormatException) { throw new InvalidOperationException("The bank key is not 32 bytes in base64"); }
    }

    /// <summary>A new box. The number comes from Talerino; one that is taken already is not written over.</summary>
    public async Task CreateAsync(Guid id, byte[] part, Contents contents)
    {
        var gate = GateOf(id);
        await gate.WaitAsync();
        try
        {
            if (File.Exists(PathOf(id))) throw new BoxThereException();
            if (Directory.EnumerateFiles(_folder).Count() >= MostFiles) throw new InvalidOperationException("Too many boxes");
            await WriteAsync(id, part, contents);
        }
        finally { gate.Release(); }
    }

    /// <summary>One at a time per box, whatever is done with it: two keys made at once would write over each other.</summary>
    private SemaphoreSlim GateOf(Guid id) => _locks[(id.GetHashCode() & int.MaxValue) % _locks.Length];

    /// <summary>Opens a box for the time of <paramref name="work"/>, one at a time per person, and wipes the key afterwards. Saved when the answer says so.</summary>
    public async Task<T> UseAsync<T>(Guid id, byte[] part, Func<Contents, Task<(T Answer, bool Save)>> work)
    {
        var gate = GateOf(id);
        await gate.WaitAsync();
        try
        {
            var contents = await ReadAsync(id, part);
            try
            {
                var (answer, save) = await work(contents);
                if (save) await WriteAsync(id, part, contents);
                return answer;
            }
            finally { CryptographicOperations.ZeroMemory(contents.PrivateKey); }
        }
        finally { gate.Release(); }
    }

    /// <summary>Only with the part: whoever reaches this container can't destroy other people's access.</summary>
    public async Task DeleteAsync(Guid id, byte[] part)
    {
        var gate = GateOf(id);
        await gate.WaitAsync();
        try
        {
            CryptographicOperations.ZeroMemory((await ReadAsync(id, part)).PrivateKey);
            File.Delete(PathOf(id));
            File.Delete(PathOf(id) + ".new");
        }
        finally { gate.Release(); }
    }

    public bool Has(Guid id) => File.Exists(PathOf(id));

    private string PathOf(Guid id) => Path.Combine(_folder, id.ToString("N"));

    private byte[] KeyOf(Guid id, ReadOnlySpan<byte> part, ReadOnlySpan<byte> salt)
    {
        if (part.Length != KeySize) throw new NoBoxException();
        Span<byte> both = stackalloc byte[KeySize * 2];
        _master.CopyTo(both);
        part.CopyTo(both[KeySize..]);
        var key = new byte[KeySize];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, both, key, salt, Encoding.ASCII.GetBytes($"ctrack bank box 1 {id:N}"));
        CryptographicOperations.ZeroMemory(both);
        return key;
    }

    private static byte[] Bound(Guid id, ReadOnlySpan<byte> head) => [.. head, .. Encoding.ASCII.GetBytes(id.ToString("N"))];

    private async Task<Contents> ReadAsync(Guid id, byte[] part)
    {
        byte[] box;
        try
        {
            var file = new FileInfo(PathOf(id));
            if (!file.Exists || file.Length is < Head + TagSize or > MostBytes) throw new NoBoxException();
            box = await File.ReadAllBytesAsync(file.FullName);
        }
        catch (FileNotFoundException) { throw new NoBoxException(); }
        if (box[0] != Version) throw new NoBoxException();
        var key = KeyOf(id, part, box.AsSpan(1, SaltSize));
        var plain = new byte[box.Length - Head - TagSize];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(box.AsSpan(1 + SaltSize, NonceSize), box.AsSpan(Head, plain.Length), box.AsSpan(Head + plain.Length), plain, Bound(id, box.AsSpan(0, Head)));
            return JsonSerializer.Deserialize<Contents>(plain) ?? throw new NoBoxException();
        }
        catch (AuthenticationTagMismatchException) { throw new NoBoxException(); }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plain); }
    }

    private async Task WriteAsync(Guid id, byte[] part, Contents contents)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(contents);
        var box = new byte[Head + plain.Length + TagSize];
        box[0] = Version;
        RandomNumberGenerator.Fill(box.AsSpan(1, SaltSize + NonceSize));
        var key = KeyOf(id, part, box.AsSpan(1, SaltSize));
        using (var aes = new AesGcm(key, TagSize))
            aes.Encrypt(box.AsSpan(1 + SaltSize, NonceSize), plain, box.AsSpan(Head, plain.Length), box.AsSpan(Head + plain.Length), Bound(id, box.AsSpan(0, Head)));
        CryptographicOperations.ZeroMemory(key);
        CryptographicOperations.ZeroMemory(plain);

        // Whole or not at all: an interrupted write must not cost somebody the key. Only this program's user may read it.
        var path = PathOf(id);
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using (var file = new FileStream(path + ".new", options))
        {
            await file.WriteAsync(box);
            file.Flush(flushToDisk: true);
        }
        File.Move(path + ".new", path, overwrite: true);
    }
}
