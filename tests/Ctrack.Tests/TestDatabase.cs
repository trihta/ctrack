using Ctrack.Migrator;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>
/// Creates a fresh database with the production roles and all migrations applied.
/// Needs CTRACK_TEST_PG: a superuser connection string, e.g.
/// Host=localhost;Username=postgres;Password=postgres;Database=postgres
/// </summary>
public sealed class TestDatabase
{
    public const string RolePassword = "test-only";
    public required string Name { get; init; }
    public required string Super { get; init; }

    public static string? SuperConnectionString => Environment.GetEnvironmentVariable("CTRACK_TEST_PG");

    /// <param name="before">Only the migrations before this one, for tests of an upgrade; <see cref="UpgradeAsync"/> applies the rest.</param>
    public static async Task<TestDatabase> CreateAsync(string? before = null)
    {
        var super = SuperConnectionString ?? throw new InvalidOperationException("CTRACK_TEST_PG is not set");
        var name = "ctrack_test_" + Guid.NewGuid().ToString("N")[..12];

        await using (var conn = new NpgsqlConnection(super))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand($"""
                do $$ begin
                  -- Test classes run in parallel; serialise role creation.
                  perform pg_advisory_xact_lock(4242);
                  if not exists (select from pg_roles where rolname = 'ctrack_app') then create role ctrack_app login password '{RolePassword}'; end if;
                  if not exists (select from pg_roles where rolname = 'ctrack_worker') then create role ctrack_worker login password '{RolePassword}'; end if;
                  if not exists (select from pg_roles where rolname = 'ctrack_admin') then create role ctrack_admin login password '{RolePassword}'; end if;
                end $$;
                """, conn);
            await cmd.ExecuteNonQueryAsync();
            // CREATE DATABASE cannot share a batch (implicit transaction) with other statements.
            await using var create = new NpgsqlCommand($"create database {name}", conn);
            await create.ExecuteNonQueryAsync();
        }

        var db = new TestDatabase { Name = name, Super = super };
        if (before is null) await db.UpgradeAsync();
        else
        {
            var some = Directory.CreateTempSubdirectory("ctrack-migrations-").FullName;
            foreach (var file in Directory.GetFiles(FindMigrations(), "*.sql").Where(f => string.CompareOrdinal(Path.GetFileName(f), before) < 0))
                File.Copy(file, Path.Combine(some, Path.GetFileName(file)));
            await Migrations.ApplyAsync(db.ConnectionString("super"), some);
            Directory.Delete(some, recursive: true);
        }
        return db;
    }

    public Task UpgradeAsync() => Migrations.ApplyAsync(ConnectionString("super"), FindMigrations());

    public string ConnectionString(string role)
    {
        var b = new NpgsqlConnectionStringBuilder(Super) { Database = Name, Pooling = false };
        if (role != "super") { b.Username = role; b.Password = RolePassword; }
        return b.ConnectionString;
    }

    private static string FindMigrations()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "db", "migrations");
            if (Directory.Exists(candidate)) return candidate;
        }
        throw new DirectoryNotFoundException("db/migrations not found above " + AppContext.BaseDirectory);
    }
}
