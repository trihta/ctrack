using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Ctrack.BackupAgent;

/// <summary>A failed backup, with one of the reasons the server knows.</summary>
public sealed class BackupFailedException(string reason, string message) : Exception(message)
{
    public string Reason => reason;
}

/// <summary>
/// The folder with the copies: "Talerino backups" inside the one chosen in Talerino. The choice comes from the server, so this is
/// where a server that was taken over is stopped: nothing is written outside this folder, and only files with this program's
/// own name pattern are ever replaced or deleted.
/// </summary>
public sealed partial class CopyStore(string chosen, string mark, Func<string, long>? freeSpace = null)
{
    public const string FolderName = "Talerino backups", OldFolderName = "cTrack backups";
    private const string Stamp = "yyyyMMdd-HHmmss";
    private readonly Func<string, long> _free = freeSpace ?? FreeSpace;

    /// <summary>Unknown for a Windows share (\\nas\x): then a full disk shows while writing.</summary>
    private static long FreeSpace(string path) => OperatingSystem.IsWindows() && path.StartsWith(@"\\", StringComparison.Ordinal)
        ? long.MaxValue : new DriveInfo(Path.GetFullPath(path)).AvailableFreeSpace;

    public string Folder => FolderIn(chosen);
    /// <summary>A folder from before the app was renamed goes on being used: its copies count, and a service may write to that one only.</summary>
    public static string FolderIn(string chosen) => Path.Combine(chosen, Directory.Exists(Path.Combine(chosen, OldFolderName)) ? OldFolderName : FolderName);

    [GeneratedRegex(@"^ctrack-(?:data|server)-([0-9a-f]{8})-(\d{8}-\d{6})\.(?:zip|tar)$")]
    private static partial Regex Name();

    /// <summary>Makes the folder if the chosen one exists. That one is never made: a missing one is usually a drive that isn't there.</summary>
    public void Open()
    {
        // The Windows service may look into its own folder only: for it the chosen one around it seems not to exist.
        if (!Path.IsPathFullyQualified(chosen) || !Directory.Exists(Folder) && !Directory.Exists(chosen))
            throw new BackupFailedException("folder", $"The folder {chosen} is not there (a drive that is not connected?).");
        try
        {
            Directory.CreateDirectory(Folder);
            // A link here would lead the copies, and the deleting, somewhere else.
            if (new DirectoryInfo(Folder).LinkTarget is not null) throw new BackupFailedException("folder", $"{Folder} is a link, not a folder.");
            foreach (var part in Directory.EnumerateFiles(Folder, $"*-{mark}.part")) File.Delete(part); // left by an interruption
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new BackupFailedException("folder", $"{Folder} cannot be written to."); }
    }

    public IReadOnlyList<(string Name, DateTime At)> Copies() => [.. Directory.EnumerateFiles(Folder).Select(Path.GetFileName).Select(n => Name().Match(n!))
        .Where(m => m.Success && m.Groups[1].Value == mark)
        .Select(m => (m.Value, DateTime.TryParseExact(m.Groups[2].Value, Stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : DateTime.MinValue))
        .Where(c => c.Item2 != DateTime.MinValue)];

    /// <summary>
    /// Writes the download under another name, checks it, and only then gives it its own: whatever carries a copy's name is
    /// complete.
    /// </summary>
    /// <param name="patience">How long the connection may stay silent.</param>
    public async Task<(string Name, long Bytes)> SaveAsync(Stream source, long? length, string sha256, bool system, DateTime now, CancellationToken ct, TimeSpan? patience = null)
    {
        const long reserve = 100_000_000; // never fill a disk to the last byte
        if (length is not { } expected) throw new BackupFailedException("network", "The server did not say how large the copy is.");
        if (_free(Folder) < expected + reserve) throw new BackupFailedException("space", "Not enough free space for the copy.");
        var name = $"ctrack-{(system ? "server" : "data")}-{mark}-{now.ToString(Stamp, CultureInfo.InvariantCulture)}.{(system ? "tar" : "zip")}";
        var part = Path.Combine(Folder, $"{name}-{mark}.part");
        try
        {
            long bytes = 0;
            byte[] hash;
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                // Everything one owns is in here: not for the other accounts of this computer. (Windows: the folder's rights.)
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                await using var file = new FileStream(part, options);
                var buffer = new byte[128 * 1024];
                while (true)
                {
                    using var silent = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    silent.CancelAfter(patience ?? TimeSpan.FromMinutes(2));
                    int read;
                    try { read = await source.ReadAsync(buffer, silent.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new BackupFailedException("network", "The download stopped halfway."); }
                    catch (Exception ex) when (ex is IOException or HttpRequestException) { throw new BackupFailedException("network", "The download was interrupted."); }
                    if (read == 0) break;
                    if (bytes + read > expected) throw new BackupFailedException("checksum", "The copy is larger than announced and was thrown away.");
                    sha.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                    bytes += read;
                }
                file.Flush(flushToDisk: true);
                hash = sha.GetHashAndReset();
            }
            if (bytes == 0 || expected != bytes || !Convert.ToHexStringLower(hash).Equals(sha256, StringComparison.OrdinalIgnoreCase))
                throw new BackupFailedException("checksum", "The copy arrived damaged and was thrown away.");
            if (!LooksRight(part, system)) throw new BackupFailedException("checksum", "What arrived is not a backup and was thrown away.");
            File.Move(part, Path.Combine(Folder, name)); // never over another file
            return (name, bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var full = false;
            try { full = _free(Folder) < 1_000_000; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw full ? new BackupFailedException("space", "The disk is full.") : new BackupFailedException("folder", $"{Folder} cannot be written to.");
        }
        finally
        {
            try { File.Delete(part); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The checksum comes from the same server as the copy, so this looks inside: a user's copy opens and has the data, the
    /// server's holds encrypted parts.
    /// </summary>
    private static bool LooksRight(string file, bool system)
    {
        try
        {
            if (!system)
            {
                using var zip = ZipFile.OpenRead(file);
                return zip.GetEntry("data.json") is not null;
            }
            using var tar = new TarReader(File.OpenRead(file));
            var parts = 0;
            while (tar.GetNextEntry() is { } entry)
            {
                var start = new byte[AgeHeader.Length];
                if (entry.DataStream is null || entry.DataStream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) < start.Length || !start.AsSpan().SequenceEqual(AgeHeader)) return false;
                parts++;
            }
            return parts >= 2; // both databases
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or FormatException) { return false; }
    }

    private static ReadOnlySpan<byte> AgeHeader => "age-encryption.org/v1"u8;

    /// <summary>Deletes what is no longer to be kept; returns how many copies are left. A copy that can't be deleted now is tried again next time.</summary>
    public int Tidy(int keepLast, int keepMonths, DateTime now, string? saved = null)
    {
        foreach (var name in Retention.ToDelete(Copies(), keepLast, keepMonths, now, saved))
            try { File.Delete(Path.Combine(Folder, name)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return Copies().Count;
    }
}
