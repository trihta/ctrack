using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ctrack.Core;

/// <summary>
/// A place for stored files, which it knows by random keys only. The server's disk today; S3-compatible or blob storage can be added
/// as another implementation, because nothing else knows where a file lies.
/// </summary>
public interface IFileStore
{
    /// <summary>Stores what <paramref name="write"/> writes. When that fails, nothing is left behind.</summary>
    Task<T> SaveAsync<T>(Guid key, Func<Stream, Task<T>> write, CancellationToken ct);
    /// <summary>The stored bytes, or null when there is no such file.</summary>
    Task<Stream?> OpenAsync(Guid key, CancellationToken ct);
    Task DeleteAsync(Guid key, CancellationToken ct);
    /// <summary>Files stored before the given moment.</summary>
    IAsyncEnumerable<Guid> ListAsync(DateTime before, CancellationToken ct);
    /// <summary>Whether this much fits and leaves enough free for everything else on the same disk, like the database.</summary>
    bool HasRoom(long bytes);
}

/// <summary>Files in a folder, spread over 256 subfolders.</summary>
public sealed class DiskFileStore(string root, long keepFree = 0) : IFileStore
{
    public bool HasRoom(long bytes)
    {
        Directory.CreateDirectory(root);
        return new DriveInfo(root).AvailableFreeSpace - bytes >= keepFree;
    }

    private const string Unfinished = ".part";

    private string PathOf(Guid key) => Path.Combine(root, key.ToString("N")[..2], key.ToString("N"));

    public async Task<T> SaveAsync<T>(Guid key, Func<Stream, Task<T>> write, CancellationToken ct)
    {
        var path = PathOf(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var part = path + Unfinished;
        try
        {
            T result;
            await using (var file = new FileStream(part, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous }))
            {
                result = await write(file);
                await file.FlushAsync(ct);
                file.Flush(flushToDisk: true); // the database will say that the file is there
            }
            File.Move(part, path);
            return result;
        }
        catch
        {
            File.Delete(part);
            throw;
        }
    }

    public Task<Stream?> OpenAsync(Guid key, CancellationToken ct)
    {
        var path = PathOf(key);
        return Task.FromResult<Stream?>(File.Exists(path) ? new FileStream(path, new FileStreamOptions { Options = FileOptions.Asynchronous | FileOptions.SequentialScan }) : null);
    }

    public Task DeleteAsync(Guid key, CancellationToken ct)
    {
        var path = PathOf(key);
        if (File.Exists(path)) File.Delete(path);
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<Guid> ListAsync(DateTime before, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        if (!Directory.Exists(root)) yield break;
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var written = File.GetLastWriteTimeUtc(path);
            if (path.EndsWith(Unfinished, StringComparison.Ordinal))
            {
                if (written < DateTime.UtcNow.AddDays(-1)) File.Delete(path); // an upload that was cut off by a crash
            }
            else if (written < before && Guid.TryParseExact(Path.GetFileName(path), "N", out var key)) yield return key;
        }
    }
}

/// <summary>A stored file can't be read: it is missing, was changed, or belongs to another key.</summary>
public sealed class FileUnreadableException(string message) : Exception(message);

/// <summary>More bytes than allowed.</summary>
public sealed class FileTooLargeException : Exception;

public sealed record StoredFile(Guid Key, byte[] WrappedKey, long Bytes, string Sha256);

/// <summary>
/// Encrypts files before they are stored. Every file has its own random key; that key is stored in the database, wrapped with the
/// server's key from .env (CTRACK_FILES_KEY). So neither the disk alone nor the database alone gives anything away.
/// Format: "CTF1", then chunks of 64 KiB, each with AES-256-GCM. The nonce holds the chunk's number and whether it is the last one,
/// and the file's storage key is authenticated with it: chunks can't be left out, reordered, cut off or put into another file.
/// </summary>
public sealed class FileVault
{
    private const int ChunkSize = 64 * 1024, TagSize = 16, NonceSize = 12, KeySize = 32, KeyIdSize = 4;
    private static readonly byte[] Magic = "CTF1"u8.ToArray();
    private readonly byte[]? _key;
    private readonly IFileStore _store;

    /// <param name="keyBase64">32 random bytes in base64; empty when files are not set up.</param>
    public FileVault(IFileStore store, string? keyBase64)
    {
        _store = store;
        if (string.IsNullOrWhiteSpace(keyBase64)) return;
        // A mistyped key switches files off and says so; the rest of the app goes on working.
        var key = new byte[KeySize + 3];
        if (keyBase64.Trim() is { Length: 44 } text && Convert.TryFromBase64String(text, key, out var n) && n == KeySize) _key = key[..KeySize];
        else KeyInvalid = true;
    }

    public bool Ready => _key is not null;
    public bool KeyInvalid { get; }
    public IFileStore Store => _store;
    /// <summary>Whether a file was stored with the key this server has now.</summary>
    public bool HasKeyFor(ReadOnlySpan<byte> wrapped) => _key is not null && wrapped.Length > KeyIdSize && wrapped.Slice(1, KeyIdSize).SequenceEqual(KeyId(_key));

    public async Task<StoredFile> SaveAsync(Stream content, long maxBytes, CancellationToken ct)
    {
        var master = _key ?? throw new InvalidOperationException("Files:Key is not set");
        var id = Guid.NewGuid();
        var fileKey = RandomNumberGenerator.GetBytes(KeySize);
        try
        {
            var (bytes, sha256) = await _store.SaveAsync(id, target => EncryptAsync(content, target, fileKey, id, maxBytes, ct), ct);
            return new StoredFile(id, Wrap(master, fileKey, id), bytes, sha256);
        }
        finally { CryptographicOperations.ZeroMemory(fileKey); }
    }

    /// <summary>Writes the readable file to the target. Every chunk is verified before it is written.</summary>
    public async Task ReadAsync(Guid id, byte[] wrappedKey, Stream target, CancellationToken ct)
    {
        await using var file = await OpenAsync(id, wrappedKey, ct);
        await file.CopyToAsync(target, ct);
    }

    /// <summary>
    /// Text found in a file, compressed and encrypted with a key made from the file's own. So searching inside documents doesn't put
    /// their words into the database.
    /// </summary>
    public byte[] SealText(Guid id, byte[] wrappedKey, string text)
    {
        var key = TextKey(id, wrappedKey);
        using var packed = new MemoryStream();
        using (var z = new System.IO.Compression.BrotliStream(packed, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true)) z.Write(System.Text.Encoding.UTF8.GetBytes(text));
        var plain = packed.ToArray();
        var sealed_ = new byte[NonceSize + plain.Length + TagSize];
        RandomNumberGenerator.Fill(sealed_.AsSpan(0, NonceSize));
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(sealed_.AsSpan(0, NonceSize), plain, sealed_.AsSpan(NonceSize, plain.Length), sealed_.AsSpan(NonceSize + plain.Length), id.ToByteArray());
        return sealed_;
    }

    public string OpenText(Guid id, byte[] wrappedKey, byte[] sealed_)
    {
        var key = TextKey(id, wrappedKey);
        if (sealed_.Length < NonceSize + TagSize) throw new FileUnreadableException("The stored text is damaged.");
        var plain = new byte[sealed_.Length - NonceSize - TagSize];
        using var aes = new AesGcm(key, TagSize);
        try { aes.Decrypt(sealed_.AsSpan(0, NonceSize), sealed_.AsSpan(NonceSize, plain.Length), sealed_.AsSpan(NonceSize + plain.Length), plain, id.ToByteArray()); }
        catch (AuthenticationTagMismatchException) { throw new FileUnreadableException("The stored text is damaged."); }
        using var z = new StreamReader(new System.IO.Compression.BrotliStream(new MemoryStream(plain), System.IO.Compression.CompressionMode.Decompress));
        return z.ReadToEnd();
    }

    private byte[] TextKey(Guid id, byte[] wrappedKey)
    {
        var fileKey = Unwrap(_key ?? throw new FileUnreadableException("The server's key for files is not set."), wrappedKey, id);
        try { return HKDF.DeriveKey(HashAlgorithmName.SHA256, fileKey, KeySize, info: "ctrack text"u8.ToArray()); }
        finally { CryptographicOperations.ZeroMemory(fileKey); }
    }

    /// <summary>
    /// Opens a file and checks its key and first chunk, so that what can go wrong mostly does before an answer has begun.
    /// </summary>
    public async Task<OpenFile> OpenAsync(Guid id, byte[] wrappedKey, CancellationToken ct)
    {
        var master = _key ?? throw new FileUnreadableException("The server's key for files is not set.");
        var fileKey = Unwrap(master, wrappedKey, id);
        var source = await _store.OpenAsync(id, ct) ?? throw new FileUnreadableException("The file is missing on the server.");
        var open = new OpenFile(source, fileKey, id);
        try { await open.StartAsync(ct); return open; }
        catch { await open.DisposeAsync(); throw; }
    }

    private static async Task<(long, string)> EncryptAsync(Stream content, Stream target, byte[] key, Guid id, long maxBytes, CancellationToken ct)
    {
        using var aes = new AesGcm(key, TagSize);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var aad = id.ToByteArray();
        byte[] chunk = new byte[ChunkSize], next = new byte[ChunkSize], sealed_ = new byte[ChunkSize + TagSize], nonce = new byte[NonceSize];
        await target.WriteAsync(Magic, ct);
        var length = await content.ReadAtLeastAsync(chunk, ChunkSize, throwOnEndOfStream: false, ct);
        long total = 0;
        for (long i = 0; ; i++)
        {
            total += length;
            if (total > maxBytes) throw new FileTooLargeException();
            hash.AppendData(chunk, 0, length);
            var nextLength = length < ChunkSize ? 0 : await content.ReadAtLeastAsync(next, ChunkSize, throwOnEndOfStream: false, ct);
            var last = nextLength == 0;
            Nonce(nonce, i, last);
            aes.Encrypt(nonce, chunk.AsSpan(0, length), sealed_.AsSpan(0, length), sealed_.AsSpan(length, TagSize), aad);
            await target.WriteAsync(sealed_.AsMemory(0, length + TagSize), ct);
            if (last) break;
            (chunk, next, length) = (next, chunk, nextLength);
        }
        return (total, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    private static void Nonce(byte[] nonce, long index, bool last)
    {
        BinaryPrimitives.WriteInt64BigEndian(nonce, index);
        BinaryPrimitives.WriteInt32BigEndian(nonce.AsSpan(8), last ? 1 : 0);
    }

    // Version 1 | which server key | nonce | sealed key | tag. The key's id only serves a clear message.
    private static byte[] Wrap(byte[] master, byte[] fileKey, Guid id)
    {
        var w = new byte[1 + KeyIdSize + NonceSize + KeySize + TagSize];
        w[0] = 1;
        KeyId(master).CopyTo(w, 1);
        var nonce = w.AsSpan(1 + KeyIdSize, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(master, TagSize);
        aes.Encrypt(nonce, fileKey, w.AsSpan(1 + KeyIdSize + NonceSize, KeySize), w.AsSpan(1 + KeyIdSize + NonceSize + KeySize), id.ToByteArray());
        return w;
    }

    private static byte[] Unwrap(byte[] master, byte[] w, Guid id)
    {
        if (w.Length != 1 + KeyIdSize + NonceSize + KeySize + TagSize || w[0] != 1) throw new FileUnreadableException("The file's key is damaged.");
        if (!w.AsSpan(1, KeyIdSize).SequenceEqual(KeyId(master))) throw new FileUnreadableException("The file was stored with another server key (CTRACK_FILES_KEY).");
        var key = new byte[KeySize];
        using var aes = new AesGcm(master, TagSize);
        try { aes.Decrypt(w.AsSpan(1 + KeyIdSize, NonceSize), w.AsSpan(1 + KeyIdSize + NonceSize, KeySize), w.AsSpan(1 + KeyIdSize + NonceSize + KeySize), key, id.ToByteArray()); }
        catch (AuthenticationTagMismatchException) { throw new FileUnreadableException("The file's key is damaged."); }
        return key;
    }

    private static byte[] KeyId(byte[] master) => HMACSHA256.HashData(master, "ctrack files key id"u8)[..KeyIdSize];

    /// <summary>A stored file being read. Gives out verified bytes only.</summary>
    public sealed class OpenFile : IAsyncDisposable
    {
        private readonly Stream _source;
        private readonly AesGcm _aes;
        private readonly byte[] _aad, _nonce = new byte[NonceSize], _plain = new byte[ChunkSize];
        private byte[] _chunk = new byte[ChunkSize + TagSize], _next = new byte[ChunkSize + TagSize];
        private int _length, _nextLength, _plainLength;
        private long _index;
        private bool _last;

        internal OpenFile(Stream source, byte[] key, Guid id)
        {
            _source = source;
            _aes = new AesGcm(key, TagSize);
            _aad = id.ToByteArray();
            CryptographicOperations.ZeroMemory(key);
        }

        internal async Task StartAsync(CancellationToken ct)
        {
            var magic = new byte[Magic.Length];
            if (await _source.ReadAtLeastAsync(magic, magic.Length, throwOnEndOfStream: false, ct) != magic.Length || !magic.AsSpan().SequenceEqual(Magic))
                throw new FileUnreadableException("The stored file is damaged.");
            _length = await _source.ReadAtLeastAsync(_chunk, _chunk.Length, throwOnEndOfStream: false, ct);
            await DecryptAsync(ct);
        }

        private async Task DecryptAsync(CancellationToken ct)
        {
            _nextLength = _length < _chunk.Length ? 0 : await _source.ReadAtLeastAsync(_next, _next.Length, throwOnEndOfStream: false, ct);
            _last = _nextLength == 0;
            if (_length < TagSize) throw new FileUnreadableException("The stored file is damaged.");
            _plainLength = _length - TagSize;
            Nonce(_nonce, _index++, _last);
            try { _aes.Decrypt(_nonce, _chunk.AsSpan(0, _plainLength), _chunk.AsSpan(_plainLength, TagSize), _plain.AsSpan(0, _plainLength), _aad); }
            catch (AuthenticationTagMismatchException) { throw new FileUnreadableException("The stored file is damaged."); }
        }

        public async Task CopyToAsync(Stream target, CancellationToken ct)
        {
            while (true)
            {
                await target.WriteAsync(_plain.AsMemory(0, _plainLength), ct);
                if (_last) return;
                (_chunk, _next, _length) = (_next, _chunk, _nextLength);
                await DecryptAsync(ct);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _aes.Dispose();
            CryptographicOperations.ZeroMemory(_plain);
            await _source.DisposeAsync();
        }
    }
}

/// <summary>What a file is, by its first bytes. Its name only decides between kinds that look the same inside.</summary>
public static class FileKind
{
    /// <summary>Kinds a browser may show itself. None of them can run a script in the app's name.</summary>
    public static bool Previewable(string contentType) => contentType is "application/pdf" or "image/jpeg" or "image/png" or "image/gif" or "image/webp";

    /// <summary>The content type, or null for something that is not a document.</summary>
    public static string? Of(ReadOnlySpan<byte> start, string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (start.IndexOf("%PDF-"u8) is >= 0 and < 1024) return "application/pdf";
        if (start.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])) return "image/jpeg";
        if (start.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return "image/png";
        if (start.StartsWith("GIF87a"u8) || start.StartsWith("GIF89a"u8)) return "image/gif";
        if (start.Length >= 12 && start.StartsWith("RIFF"u8) && start[8..12].SequenceEqual("WEBP"u8)) return "image/webp";
        if (start.Length >= 12 && start[4..8].SequenceEqual("ftyp"u8) && start[8..12] is var brand
            && (brand.SequenceEqual("heic"u8) || brand.SequenceEqual("heix"u8) || brand.SequenceEqual("mif1"u8) || brand.SequenceEqual("msf1"u8) || brand.SequenceEqual("heif"u8))) return "image/heif";
        if (start.StartsWith((ReadOnlySpan<byte>)[0x49, 0x49, 0x2A, 0x00]) || start.StartsWith((ReadOnlySpan<byte>)[0x4D, 0x4D, 0x00, 0x2A])) return "image/tiff";
        if (start.StartsWith("PK\x03\x04"u8)) return ext switch
        {
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            ".odt" => "application/vnd.oasis.opendocument.text",
            ".ods" => "application/vnd.oasis.opendocument.spreadsheet",
            _ => "application/zip",
        };
        if (start.StartsWith((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1])) return ext switch
        {
            ".doc" => "application/msword", ".xls" => "application/vnd.ms-excel", ".msg" => "application/vnd.ms-outlook", _ => null,
        };
        if (start.StartsWith("{\\rtf"u8)) return "application/rtf";
        // Text, whatever it is called: it is only ever sent as a download of plain text.
        if (start.Length > 0 && start.IndexOf((byte)0) < 0 && System.Text.Unicode.Utf8.IsValid(Whole(start))) return ext switch { ".csv" => "text/csv", ".md" => "text/markdown", _ => "text/plain" };
        return null;
    }

    /// <summary>Without a character that the sample cut in half.</summary>
    private static ReadOnlySpan<byte> Whole(ReadOnlySpan<byte> s)
    {
        for (var back = 1; back <= 3 && back <= s.Length; back++)
        {
            var b = s[^back];
            if ((b & 0xC0) == 0x80) continue; // the middle of a character
            var need = b >= 0xF0 ? 4 : b >= 0xE0 ? 3 : b >= 0xC0 ? 2 : 1;
            return need > back ? s[..^back] : s;
        }
        return s;
    }
}
