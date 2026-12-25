using System.Diagnostics;
using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Ctrack.Versions;
using Npgsql;

namespace Ctrack.Migrator;

/// <summary>
/// "backup": makes a copy of the whole server when app.system_backups asks for one. Runs in a container of its own with the
/// database's superuser password and no way in or out but the database, so the API and the admin console never hold that right.
/// Each database is dumped and encrypted in one pipe: nothing readable touches the disk. The key is the public half of the
/// recovery key from the server's .env; nothing in the database can change it.
/// The stored documents go along as one more encrypted part: the program that fetches the copy takes only parts made with age.
/// </summary>
public sealed partial class SystemBackup(string connectionString, string recipient, string directory, TextWriter log, string? files = null)
{
    private static readonly string[] Databases = ["ctrack", "ctrack_admin"];

    [GeneratedRegex("^age1[a-z0-9]{58}$")]
    private static partial Regex Recipient();

    /// <summary>
    /// Lets the schema's owner see and stop what the app's and the worker's connections do (0025, the admin console's Database page).
    /// New servers get this from deploy/postgres/init-roles.sh; only a superuser can add it later, and this is the one service that is.
    /// The owner can read every table anyway, and SET false keeps it from acting as the two roles. Doing it again changes nothing.
    /// </summary>
    public static async Task AllowActivityAsync(string connectionString, CancellationToken ct)
    {
        await using var data = NpgsqlDataSource.Create(connectionString);
        await using var grant = data.CreateCommand("grant ctrack_app, ctrack_worker to ctrack_owner with inherit true, set false");
        await grant.ExecuteNonQueryAsync(ct);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var allowed = false;
        while (!ct.IsCancellationRequested)
        {
            // By itself: a backup must never fail because of a page of the console.
            if (!allowed)
            {
                try { await AllowActivityAsync(connectionString, ct); allowed = true; }
                catch (NpgsqlException) { /* the next round tries again; the console says what it cannot show */ }
            }
            try { await RunOnceAsync(ct); }
            // The database restarts or isn't migrated yet: the next round tries again.
            catch (NpgsqlException ex) { log.WriteLine($"The database cannot be used now ({ex.SqlState ?? ex.GetType().Name})."); }
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Makes the copy that is asked for, if any. True when it made one or failed at it.</summary>
    public async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        await using var data = NpgsqlDataSource.Create(connectionString);
        await using var find = data.CreateCommand("select id from app.system_backups where created_at is null and error is null order by requested_at limit 1");
        if (await find.ExecuteScalarAsync(ct) is not Guid id) return false;

        string? error = null, sha256 = null;
        long bytes = 0;
        var missing = 0;
        try { (error, bytes, sha256, missing) = await MakeAsync(id, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            log.WriteLine($"The backup failed: {ex.GetType().Name}");
            error = "other";
        }
        await using var save = data.CreateCommand("""
            update app.system_backups set error = @e, bytes = @b, sha256 = @s, with_files = @f and @e is null and @m = 0, missing_files = @m, created_at = case when @e is null then now() end, finished_at = now() where id = @id
            """);
        save.Parameters.Add(new NpgsqlParameter("e", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)error ?? DBNull.Value });
        save.Parameters.Add(new NpgsqlParameter("b", NpgsqlTypes.NpgsqlDbType.Bigint) { Value = error is null ? bytes : DBNull.Value });
        save.Parameters.Add(new NpgsqlParameter("s", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)sha256 ?? DBNull.Value });
        save.Parameters.AddWithValue("f", files is not null);
        save.Parameters.AddWithValue("m", missing);
        save.Parameters.AddWithValue("id", id);
        await save.ExecuteNonQueryAsync(ct);
        log.WriteLine(error is null ? $"Backup ready, {bytes} bytes." : $"No backup: {error}.");
        return true;
    }

    private const string FilesKey = "CTRACK_FILES_KEY";
    private static readonly string[] SignInKeys = ["CTRACK_SIGNIN_KEY", "CTRACK_PASSWORD_KEY"];

    private async Task<(string? Error, long Bytes, string? Sha256, int Missing)> MakeAsync(Guid id, CancellationToken ct)
    {
        if (!Recipient().IsMatch(recipient)) return ("key", 0, null, 0);
        Directory.CreateDirectory(directory);
        // What an interrupted run left behind.
        foreach (var old in Directory.EnumerateFiles(directory).Where(f => !f.EndsWith(".tar", StringComparison.Ordinal))) File.Delete(old);

        await using (var data = NpgsqlDataSource.Create(connectionString))
        await using (var size = data.CreateCommand("select sum(pg_database_size(datname))::bigint from pg_database where datname in ('ctrack', 'ctrack_admin')"))
            // A dump is compressed, so twice (parts and the finished file) the databases' size is on the safe side.
            if (new DriveInfo(directory).AvailableFreeSpace < 2 * (long)(await size.ExecuteScalarAsync(ct))! + 2 * StoredFiles().Sum(f => f.Length)) return ("space", 0, null, 0);

        var finished = Path.Combine(directory, $"{id}.tar");
        var parts = new List<string>();
        try
        {
            foreach (var database in Databases)
            {
                var part = Path.Combine(directory, $"{database}.dump.age");
                parts.Add(part);
                if (!await DumpAsync(database, part, ct)) return ("other", 0, null, 0);
            }
            // After the dump: every document it knows is on the disk, because nothing is deleted while a backup is asked for.
            var missing = 0;
            if (files is not null)
            {
                var part = Path.Combine(directory, "files.tar.age");
                parts.Add(part);
                missing = await MissingAsync(ct);
                if (missing > 0) log.WriteLine($"{missing} documents have no file on the disk, so the copy lacks them too.");
                if (!await PackFilesAsync(part, ct)) return ("other", 0, null, 0);
                // Without the server's key the documents can't be opened, so it goes along, readable only with the recovery key.
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(FilesKey)))
                {
                    var key = Path.Combine(directory, "files.key.age");
                    parts.Add(key);
                    if (!await PipeAsync("set -o pipefail; printenv \"$1\" | age -r \"$2\" -o \"$3\"", FilesKey, key, ct)) return ("other", 0, null, 0);
                }
            }
            // The keys for signing in: without them nobody's password or second factor works after a restore. Both lines as they stand in .env.
            if (SignInKeys.Any(k => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(k))))
            {
                var keys = Path.Combine(directory, "signin.keys.age");
                parts.Add(keys);
                if (!await PipeAsync("set -o pipefail; for k in $1; do printf '%s=%s\\n' \"$k\" \"$(printenv \"$k\")\"; done | age -r \"$2\" -o \"$3\"", string.Join(' ', SignInKeys), keys, ct)) return ("other", 0, null, 0);
            }
            // What is needed to put it back. Encrypted like the rest: the backup program refuses a copy with any other part.
            var manifest = Path.Combine(directory, $"{CopyManifest.FileName}.age");
            parts.Add(manifest);
            await using (var data = NpgsqlDataSource.Create(connectionString))
                if (!await PipeAsync("set -o pipefail; printf '%s\\n' \"$1\" | age -r \"$2\" -o \"$3\"", CopyManifest.Of("server", await Migrations.NewestAsync(data, ct)).ToJson(), manifest, ct)) return ("other", 0, null, 0);
            await using (var tar = new TarWriter(new FileStream(finished + ".new", FileMode.Create, FileAccess.Write)))
                foreach (var part in parts) await tar.WriteEntryAsync(part, Path.GetFileName(part), ct);
            string sha256;
            await using (var file = File.OpenRead(finished + ".new")) sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
            File.Move(finished + ".new", finished, overwrite: true);
            // The server keeps the newest only; the copies are kept by the program that fetches them.
            foreach (var old in Directory.EnumerateFiles(directory, "*.tar").Where(f => f != finished)) File.Delete(old);
            return (null, new FileInfo(finished).Length, sha256, missing);
        }
        finally
        {
            foreach (var part in parts) File.Delete(part);
        }
    }

    private IEnumerable<FileInfo> StoredFiles() => files is null || !Directory.Exists(files) ? []
        : new DirectoryInfo(files).EnumerateFiles("*", SearchOption.AllDirectories).Where(f => f.Extension != ".part"); // still arriving

    /// <summary>Documents the database knows and the disk doesn't: after a restore without the files, for example.</summary>
    private async Task<int> MissingAsync(CancellationToken ct)
    {
        var stored = StoredFiles().Select(f => f.Name).ToHashSet();
        await using var data = NpgsqlDataSource.Create(connectionString);
        await using var all = data.CreateCommand("select replace(storage_key::text, '-', '') from app.document_versions where store = 'disk'");
        await using var r = await all.ExecuteReaderAsync(ct);
        var missing = 0;
        while (await r.ReadAsync(ct)) if (!stored.Contains(r.GetString(0))) missing++;
        return missing;
    }

    // tar's 1 only says that something was added meanwhile, which belongs to the next copy.
    private Task<bool> PackFilesAsync(string target, CancellationToken ct) => PipeAsync(
        "set -o pipefail; mkdir -p /tmp/none; [ -d \"$1\" ] || set -- /tmp/none \"$2\" \"$3\"; { tar -C \"$1\" --exclude='*.part' -cf - . || [ $? = 1 ]; } | age -r \"$2\" -o \"$3\"", files!, target, ct);

    // Without what is on its way between the server and somebody's computer: a second later it wouldn't be there either.
    private Task<bool> DumpAsync(string database, string target, CancellationToken ct) =>
        PipeAsync("set -o pipefail; pg_dump -Fc --exclude-table-data=app.plugin_questions \"$1\" | age -r \"$2\" -o \"$3\"", database, target, ct);

    private async Task<bool> PipeAsync(string script, string what, string target, CancellationToken ct)
    {
        var c = new NpgsqlConnectionStringBuilder(connectionString);
        // The values are the script's arguments, never part of its text. pipefail: a dump that breaks off isn't a backup.
        var info = new ProcessStartInfo("bash", ["-c", script, "backup", what, recipient, target])
        {
            RedirectStandardError = true,
            Environment = { ["PGHOST"] = c.Host, ["PGPORT"] = c.Port.ToString(), ["PGUSER"] = c.Username, ["PGPASSWORD"] = c.Password },
        };
        using var process = Process.Start(info)!;
        var errors = await process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0) log.WriteLine($"Packing or encrypting failed for {what}: {errors.Trim()}");
        return process.ExitCode == 0;
    }
}
