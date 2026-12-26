using System.Runtime.InteropServices;
using System.Text.Json;
using Ctrack.Core;
using Ctrack.Migrator;
using Ctrack.Versions;

if (args is ["backup"])
{
    var super = Environment.GetEnvironmentVariable("CTRACK_BACKUP_CS") ?? throw new InvalidOperationException("Set CTRACK_BACKUP_CS to the superuser's connection string");
    using var stop = new CancellationTokenSource();
    using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Cancel(); });
    var backup = new SystemBackup(super, Environment.GetEnvironmentVariable("BACKUP_AGE_RECIPIENT") ?? "",
        Environment.GetEnvironmentVariable("CTRACK_BACKUP_PATH") ?? "/data/backups", Console.Out, Environment.GetEnvironmentVariable("CTRACK_FILES_PATH"));
    try { await backup.RunAsync(stop.Token); }
    catch (OperationCanceledException) { }
    return 0;
}

// What deploy/backup.sh puts beside the parts of the nightly backup.
if (args is ["manifest"])
{
    await using var data = Npgsql.NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("CTRACK_MIGRATOR_CS") ?? throw new InvalidOperationException("Set CTRACK_MIGRATOR_CS"));
    Console.WriteLine(CopyManifest.Of("server", await Migrations.NewestAsync(data, default)).ToJson());
    return 0;
}

// Before a restore: can this server take that copy? Its manifest comes in on stdin (docs/operations.md).
if (args is ["check-copy"])
{
    CopyManifest manifest;
    try { manifest = CopyManifest.Parse(await Console.In.ReadToEndAsync()); }
    catch (JsonException) { Console.Error.WriteLine("That is not the manifest.json of a Talerino copy."); return 2; }
    Console.WriteLine($"The copy was made on {manifest.MadeAt:yyyy-MM-dd HH:mm} UTC by server {Build.Name(manifest.ServerBuild)}. This server is {Build.Name(Build.Text)}.");
    if (manifest.Problem(Schema.Newest, Compatibility.Current.Copies.Format) is { } problem) { Console.WriteLine(problem); return 1; }
    Console.WriteLine("This server can take it.");
    return 0;
}

var connectionString = Environment.GetEnvironmentVariable("CTRACK_MIGRATOR_CS")
    ?? throw new InvalidOperationException("Set CTRACK_MIGRATOR_CS to the schema owner's connection string");
if (SignInLinks.Knows(args)) return await SignInLinks.RunAsync(connectionString, Environment.GetEnvironmentVariable("CTRACK_DOMAIN"), args, Console.Out, Console.Error);
var directory = args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "migrations");

Console.WriteLine($"Talerino server, {Build.Name(Build.Text)}");
await Migrations.ApplyAsync(connectionString, directory, Console.Out);
return 0;
