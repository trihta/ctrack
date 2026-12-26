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

    public static string? SuperConnectionString => Environment.GetEnvironmentVariable("CTRACK_TEST_PG") is { Length: > 0 } cs && cs != "none" ? cs : null;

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
            // As deploy/postgres/init-roles.sh leaves it: a role may connect, and nothing else, not even make a temporary table.
            await using var rights = new NpgsqlCommand($"revoke all on database {name} from public; grant connect on database {name} to ctrack_app, ctrack_worker, ctrack_admin", conn);
            await rights.ExecuteNonQueryAsync();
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

/// <summary>
/// Most tests need PostgreSQL and end at once without it, which looks like a pass. So that nobody takes that for a tested change, this one fails then.
/// Who only wants the others says so: CTRACK_TEST_PG=none.
/// </summary>
public sealed class DatabaseThereTests
{
    [Fact]
    public async Task The_tests_that_need_a_database_have_one()
    {
        if (Environment.GetEnvironmentVariable("CTRACK_TEST_PG") == "none") return;
        Assert.True(TestDatabase.SuperConnectionString is not null, "CTRACK_TEST_PG is not set, so most tests checked nothing (docs/testing.md). Set it, or set it to \"none\" to run only those without a database.");
        await using var conn = new NpgsqlConnection(TestDatabase.SuperConnectionString);
        await conn.OpenAsync();
    }
}
