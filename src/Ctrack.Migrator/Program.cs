using Ctrack.Migrator;

var connectionString = Environment.GetEnvironmentVariable("CTRACK_MIGRATOR_CS")
    ?? throw new InvalidOperationException("Set CTRACK_MIGRATOR_CS to the schema owner's connection string");
var directory = args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "migrations");

await Migrations.ApplyAsync(connectionString, directory, Console.Out);
