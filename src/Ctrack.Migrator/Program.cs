using System.Runtime.InteropServices;
using Ctrack.Migrator;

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

var connectionString = Environment.GetEnvironmentVariable("CTRACK_MIGRATOR_CS")
    ?? throw new InvalidOperationException("Set CTRACK_MIGRATOR_CS to the schema owner's connection string");
if (SignInLinks.Knows(args)) return await SignInLinks.RunAsync(connectionString, Environment.GetEnvironmentVariable("CTRACK_DOMAIN"), args, Console.Out, Console.Error);
var directory = args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "migrations");

await Migrations.ApplyAsync(connectionString, directory, Console.Out);
return 0;
