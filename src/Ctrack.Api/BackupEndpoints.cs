using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Ctrack.Core;
using Ctrack.Versions;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

public sealed record BackupPairingBody(string? Name);
/// <param name="Folder">Absolute folder on the user's computer; null while not chosen (nothing is saved then).</param>
/// <param name="At">Time of day on that computer, HH:mm.</param>
/// <param name="Weekday">1 = Monday, for weekly backups.</param>
/// <param name="KeepMonths">Besides the newest copies, one per month for this many months.</param>
public sealed record BackupSettingsBody(string Name, string? Folder, string Every, int Weekday, int MonthDay, string At, int KeepLast, int KeepMonths, bool Paused);
public sealed record BackupReportBody(long? Bytes, int? Copies, string? Error);

/// <summary>
/// A user's own backups. A small program on their computer, paired with a one-time code, fetches a full copy of their data and
/// stores it there. Users set folder, schedule and retention in the app; the program talks to /agent/backup/* with its own token,
/// which can fetch its owner's export and report how it went, nothing else. The same program, paired in the admin console,
/// fetches the server's own backup: a file that the backup service encrypted, which this app can't read or make.
/// </summary>
public static class BackupEndpoints
{
    public const string TokenPrefix = "ctrb_";
    private static readonly string[] Errors = ["folder", "space", "network", "checksum", "server", "other"];

    private static Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) =>
        Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), work));

    private static async Task<(Guid Agent, Guid? Owner)?> AuthenticateAsync(HttpContext ctx, NpgsqlDataSource data)
    {
        var header = ctx.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer " + TokenPrefix, StringComparison.Ordinal)) return null;
        await using var cmd = data.CreateCommand("select r_agent, r_owner from app.backup_agent_authenticate(@h)");
        cmd.Parameters.Add(new NpgsqlParameter("h", NpgsqlDbType.Bytea) { Value = AgentEndpoints.Hash(header["Bearer ".Length..].Trim()) });
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return null;
        VersionEndpoints.SayBuild(ctx);
        return (r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1));
    }

    private static async Task<(string State, Guid Id, string? Sha256, string? Error, int Missing)> PrepareAsync(NpgsqlDataSource data, Guid agent)
    {
        await using var cmd = data.CreateCommand("select r_state, r_id, r_sha256, r_error, r_missing from app.system_backup_prepare(@a)");
        cmd.Parameters.AddWithValue("a", agent);
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return (r.GetString(0), r.IsDBNull(1) ? Guid.Empty : r.GetGuid(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetInt32(4));
    }

    /// <summary>The encrypted file on the volume that the backup service writes and this app only reads.</summary>
    private static string? SystemFile(IConfiguration config, Guid id)
    {
        var path = Path.GetFullPath(Path.Combine(config["Backups:SystemPath"] ?? "/data/backups", $"{id}.tar"));
        return File.Exists(path) ? path : null;
    }

    public static void MapBackupEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/backups").RequireAuthorization();

        // "late": the last good copy is older than the schedule allows, with two days of grace for a computer that was off.
        api.MapGet("", (HttpContext ctx, Db db, Compatibility rules) => Run(ctx, db, async (c, t) =>
            Results.Ok((await Cmd(c, t, """
                select a.id, a.name, a.created_at as "createdAt", a.revoked_at as "revokedAt", a.folder, a.every, a.weekday, a.month_day as "monthDay",
                       to_char(a.at_time, 'HH24:MI') as at, a.keep_last as "keepLast", a.keep_months as "keepMonths", a.paused, a.requested_at as "requestedAt",
                       a.version, a.status, a.last_heartbeat_at as "lastHeartbeatAt", coalesce(a.last_heartbeat_at > now() - interval '5 minutes', false) as online,
                       a.missing_files as "missingFiles", ok.at as "lastGoodAt", ok.bytes as "lastGoodBytes", ok.copies,
                       (a.revoked_at is null and not a.paused
                        and coalesce(ok.at, a.created_at) < now() - ('1 ' || a.every)::interval - interval '2 days') as late,
                       coalesce((select json_agg(json_build_object('at', r.at, 'bytes', r.bytes, 'error', r.error) order by r.id desc)
                                 from (select * from app.backup_runs where agent_id = a.id order by id desc limit 10) r), '[]') as runs
                from app.backup_agents a
                left join lateral (select at, bytes, copies from app.backup_runs where agent_id = a.id and error is null order by id desc limit 1) ok on true
                order by a.revoked_at nulls first, a.created_at
                """).RowsAsync()).WithFit(rules, Compatibility.BackupAgent))));

        api.MapPost("/pairing", (BackupPairingBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var code = PairingCode.New();
            var expires = await Cmd(c, t, "insert into app.backup_agent_pairings (code_hash, name) values (@h, @n) returning expires_at")
                .P("h", AgentEndpoints.Hash(AgentEndpoints.NormalizeCode(code)), NpgsqlDbType.Bytea).P("n", b.Name?.Trim(), NpgsqlDbType.Text).ExecuteScalarAsync();
            return Results.Ok(new { code, expiresAt = expires });
        }));

        api.MapPut("/{id:guid}", (Guid id, BackupSettingsBody b, HttpContext ctx, Db db) =>
        {
            var folder = string.IsNullOrWhiteSpace(b.Folder) ? null : b.Folder.Trim();
            if (string.IsNullOrWhiteSpace(b.Name) || b.Name.Trim().Length > 100) return Task.FromResult(Results.BadRequest("Enter a name for the backup"));
            if (folder is not null && !BackupFolder.IsValid(folder)) return Task.FromResult(Results.BadRequest(@"Enter the complete folder path, e.g. C:\Backups or /home/ana/backups"));
            if (!TimeOnly.TryParseExact(b.At, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) return Task.FromResult(Results.BadRequest("Enter the time as HH:mm"));
            return Run(ctx, db, async (c, t) =>
            {
                var n = await Cmd(c, t, """
                    update app.backup_agents set name = @name, folder = @folder, every = @every, weekday = @weekday, month_day = @monthDay, at_time = @at,
                      keep_last = @last, keep_months = @months, paused = @paused where id = @id and revoked_at is null
                    """).P("name", b.Name.Trim(), NpgsqlDbType.Text).P("folder", folder, NpgsqlDbType.Text).P("every", b.Every, NpgsqlDbType.Text)
                    .P("weekday", b.Weekday, NpgsqlDbType.Integer).P("monthDay", b.MonthDay, NpgsqlDbType.Integer).P("at", at, NpgsqlDbType.Time)
                    .P("last", b.KeepLast, NpgsqlDbType.Integer).P("months", b.KeepMonths, NpgsqlDbType.Integer).P("paused", b.Paused, NpgsqlDbType.Boolean)
                    .P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                if (n > 0) await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "backup.settings", id.ToString());
                return n == 0 ? Results.NotFound() : Results.NoContent();
            });
        });

        api.MapPost("/{id:guid}/now", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            await Cmd(c, t, "update app.backup_agents set requested_at = now() where id = @id and revoked_at is null").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync() == 0
                ? Results.NotFound() : Results.NoContent()));

        api.MapPost("/{id:guid}/revoke", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "update app.backup_agents set revoked_at = now() where id = @id and revoked_at is null").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            if (n > 0) await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "backup.revoke", id.ToString());
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        // A revoked one goes from the list, with the history of its backups. The copies are on that computer and stay there.
        api.MapDelete("/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "delete from app.backup_agents where id = @id and revoked_at is not null").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            if (n > 0) await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "backup.delete", id.ToString());
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        // ---------- for the program (bearer token, no user session) ----------
        var agent = app.MapGroup("/agent/backup");

        agent.MapPost("/pair", async (AgentPairBody b, HttpContext ctx, NpgsqlDataSource data, Compatibility rules) =>
        {
            if (VersionEndpoints.TooOld(ctx, rules, Compatibility.BackupAgent) is { } tooOld) return tooOld; // before the code is used up
            var code = AgentEndpoints.NormalizeCode(b.Code ?? "");
            if (code.Length != 8) return Results.BadRequest("The pairing code has 8 characters, like ABCD-2345");
            var token = TokenPrefix + AgentEndpoints.Base64Url(RandomNumberGenerator.GetBytes(32));
            try
            {
                await using var cmd = data.CreateCommand("select app.backup_agent_pair(@c, @n, @t)");
                cmd.Parameters.Add(new NpgsqlParameter("c", NpgsqlDbType.Bytea) { Value = AgentEndpoints.Hash(code) });
                cmd.Parameters.Add(new NpgsqlParameter("n", NpgsqlDbType.Text) { Value = (object?)b.Name?.Trim() ?? DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("t", NpgsqlDbType.Bytea) { Value = AgentEndpoints.Hash(token) });
                var agentId = (Guid)(await cmd.ExecuteScalarAsync())!;
                return Results.Ok(new { agentId, token }); // shown once, stored hashed
            }
            catch (PostgresException e) when (e.SqlState == PgErrors.InvalidAuthorization)
            {
                return Results.Problem("The pairing code is invalid or has expired", statusCode: StatusCodes.Status401Unauthorized);
            }
        });

        agent.MapPost("/heartbeat", async (JsonElement status, HttpContext ctx, NpgsqlDataSource data, Compatibility rules) =>
        {
            if (await AuthenticateAsync(ctx, data) is not { } who) return Results.Unauthorized();
            var raw = status.GetRawText();
            if (status.ValueKind != JsonValueKind.Object || raw.Length > 4096) return Results.BadRequest("Status must be a small JSON object");
            var version = ctx.Request.Headers["X-Agent-Version"].ToString();
            await using var cmd = data.CreateCommand("select app.backup_agent_heartbeat(@a, @v, @s::jsonb)::text");
            cmd.Parameters.Add(new NpgsqlParameter("a", NpgsqlDbType.Uuid) { Value = who.Agent });
            cmd.Parameters.Add(new NpgsqlParameter("v", NpgsqlDbType.Text) { Value = version.Length is > 0 and <= 40 ? version : DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("s", NpgsqlDbType.Text) { Value = raw });
            if (await cmd.ExecuteScalarAsync() is not string settings) return Results.Unauthorized();
            // Written down first, so that its owner sees in the app that it is there and too old.
            return VersionEndpoints.TooOld(ctx, rules, Compatibility.BackupAgent) ?? Results.Content(settings, "application/json");
        });

        // The server's copy takes a while: the program asks until it is ready. A user's own is made while it is downloaded.
        agent.MapPost("/prepare", async (HttpContext ctx, NpgsqlDataSource data, IConfiguration config, Compatibility rules) =>
        {
            if (await AuthenticateAsync(ctx, data) is not { } who) return Results.Unauthorized();
            if (VersionEndpoints.TooOld(ctx, rules, Compatibility.BackupAgent) is { } tooOld) return tooOld;
            if (who.Owner is not null) return Results.Ok(new { state = "ready", error = (string?)null });
            var copy = await PrepareAsync(data, who.Agent);
            return Results.Ok(new { state = copy.State == "ready" && SystemFile(config, copy.Id) is null ? "waiting" : copy.State, error = copy.Error });
        });

        // The owner's full copy, built as the owner, so row-level security decides what is in it. The checksum lets the program verify the file.
        agent.MapGet("/download", async (HttpContext ctx, NpgsqlDataSource data, Db db, FileVault vault, IConfiguration config, Compatibility rules) =>
        {
            if (await AuthenticateAsync(ctx, data) is not { } who) return Results.Unauthorized();
            if (VersionEndpoints.TooOld(ctx, rules, Compatibility.BackupAgent) is { } tooOld) return tooOld;
            ctx.Response.Headers.CacheControl = "private, no-store";
            if (who.Owner is not { } owner)
            {
                var copy = await PrepareAsync(data, who.Agent);
                if (copy.State != "ready" || SystemFile(config, copy.Id) is not { } path) return Results.Conflict("Ask for a copy first");
                await using var audit = data.CreateCommand("insert into app.audit_log (actor_kind, actor, action, target) values ('system', 'backup', 'backup.system_download', @t)");
                audit.Parameters.AddWithValue("t", who.Agent.ToString());
                await audit.ExecuteNonQueryAsync();
                ctx.Response.Headers["X-Content-SHA256"] = copy.Sha256;
                // As for a user's own copy: the program keeps its older ones, which may still have those files.
                if (copy.Missing > 0) ctx.Response.Headers["X-Missing-Files"] = copy.Missing.ToString(CultureInfo.InvariantCulture);
                return Results.File(path, "application/x-tar", "ctrack-system-backup.tar", enableRangeProcessing: true);
            }
            FileStream file;
            int missing;
            try { (file, missing) = await ExportEndpoints.CreateAsync(db, vault, owner, decimalComma: false, raw: true,
                (c, t) => Audit.WriteAsync(c, t, "user", owner.ToString(), "backup.download", who.Agent.ToString()), ctx.RequestAborted); }
            catch (IOException) { return ExportEndpoints.NoSpace(); }
            await using (var note = data.CreateCommand("select app.backup_agent_missing(@a, @n)"))
            {
                note.Parameters.AddWithValue("a", who.Agent);
                note.Parameters.AddWithValue("n", missing);
                await note.ExecuteNonQueryAsync();
            }
            // The program then keeps its older copies, which may still have them.
            if (missing > 0) ctx.Response.Headers["X-Missing-Files"] = missing.ToString(CultureInfo.InvariantCulture);
            ctx.Response.RegisterForDisposeAsync(file);
            ctx.Response.Headers["X-Content-SHA256"] = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ctx.RequestAborted));
            file.Position = 0;
            return Results.File(file, "application/zip", "ctrack-backup.zip");
        }).RequireRateLimiting(ExportEndpoints.RatePolicy);

        agent.MapPost("/runs", async (BackupReportBody b, HttpContext ctx, NpgsqlDataSource data) =>
        {
            if (await AuthenticateAsync(ctx, data) is not { } who) return Results.Unauthorized();
            if (b.Error is null ? b.Bytes is not >= 0 : !Errors.Contains(b.Error)) return Results.BadRequest("Report bytes, or one of the known errors");
            if (b.Copies is < 0) return Results.BadRequest("Copies cannot be negative");
            await using var cmd = data.CreateCommand("select app.backup_agent_report(@a, @b, @c, @e)");
            cmd.Parameters.Add(new NpgsqlParameter("a", NpgsqlDbType.Uuid) { Value = who.Agent });
            cmd.Parameters.Add(new NpgsqlParameter("b", NpgsqlDbType.Bigint) { Value = (object?)b.Bytes ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("c", NpgsqlDbType.Integer) { Value = (object?)b.Copies ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("e", NpgsqlDbType.Text) { Value = (object?)b.Error ?? DBNull.Value });
            await cmd.ExecuteNonQueryAsync();
            return Results.NoContent();
        });
    }
}
