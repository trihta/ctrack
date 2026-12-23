using System.Text.Json;
using Ctrack.Core;
using Npgsql;
using NpgsqlTypes;

namespace Ctrack.Admin;

public sealed record MethodTest(bool? Ok, string Text);
/// <param name="Settings">Without the secret, which this console can write but not read.</param>
public sealed record MethodRow(Guid Id, SignInKind Kind, string Name, int Position, bool Enabled, Dictionary<string, string> Settings, bool HasSecret,
    DateTime? TestRequestedAt, DateTime? TestedAt, IReadOnlyList<MethodTest> Results)
{
    public bool Testing => TestRequestedAt is { } asked && (TestedAt is null || TestedAt < asked);
}
public sealed record JoinSettings(bool? Open, string[]? Addresses);
/// <param name="State">open, used, withdrawn or expired.</param>
public sealed record InvitationRow(Guid Id, string Email, string Name, DateTime CreatedAt, DateTime ExpiresAt, string State);

/// <summary>
/// The Sign-in page. ctrack_admin writes methods and invitations; it has no grant on hashes, second factors, sessions or links, and
/// nothing here ties a way of signing in to a person (0033_sign_in.sql).
/// </summary>
public sealed partial class AdminData
{
    public async Task<List<MethodRow>> MethodsAsync()
    {
        await using var cmd = data.CreateCommand("""
            select id, kind, name, position, enabled, settings::text, has_secret, test_requested_at, tested_at, test_result::text from app.sign_in_methods order by position, name, id
            """);
        await using var r = await cmd.ExecuteReaderAsync();
        var list = new List<MethodRow>();
        while (await r.ReadAsync())
            if (SignInKind.Find(r.GetString(1)) is { } kind)
                list.Add(new MethodRow(r.GetGuid(0), kind, r.GetString(2), r.GetInt32(3), r.GetBoolean(4), SignInKind.Read(r.GetString(5)), r.GetBoolean(6),
                    r.IsDBNull(7) ? null : r.GetDateTime(7), r.IsDBNull(8) ? null : r.GetDateTime(8), r.IsDBNull(9) ? [] : Results(r.GetString(9))));
        return list;
    }

    private static List<MethodTest> Results(string json) =>
        [.. JsonDocument.Parse(json).RootElement.EnumerateArray().Select(e => new MethodTest(e.GetProperty("ok") is { ValueKind: JsonValueKind.True or JsonValueKind.False } ok ? ok.GetBoolean() : null, e.GetProperty("text").GetString() ?? ""))];

    /// <param name="id">Null: a new one.</param>
    /// <param name="secret">Sealed.</param>
    /// <param name="keepSecret">What is stored stays. It can't be read here, so the change doesn't mention it.</param>
    public Task SaveMethodAsync(Guid? id, SignInKind kind, string name, int position, bool enabled, Dictionary<string, string> settings, byte[]? secret, bool keepSecret, string adminName) => ChangeAsync(
        id is null ? "insert into app.sign_in_methods (kind, name, position, enabled, settings, secret_sealed) values (@k, @n, @p, @e, @s, @x)"
            : $"update app.sign_in_methods set name = @n, position = @p, enabled = @e, settings = @s{(keepSecret ? "" : ", secret_sealed = @x")} where id = @id", cmd =>
        {
            if (id is null) cmd.Parameters.AddWithValue("k", kind.Id); else cmd.Parameters.AddWithValue("id", id.Value);
            cmd.Parameters.AddWithValue("n", name);
            cmd.Parameters.AddWithValue("p", position);
            cmd.Parameters.AddWithValue("e", enabled);
            cmd.Parameters.Add(new NpgsqlParameter("s", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(settings) });
            if (id is null || !keepSecret) cmd.Parameters.Add(new NpgsqlParameter("x", NpgsqlDbType.Bytea) { Value = (object?)secret ?? DBNull.Value });
        }, adminName, "sign_in.method_saved", id?.ToString() ?? kind.Id);

    public Task<bool> SwitchMethodAsync(Guid id, bool on, string adminName) => ChangeAsync("update app.sign_in_methods set enabled = @e where id = @id", cmd =>
    {
        cmd.Parameters.AddWithValue("e", on);
        cmd.Parameters.AddWithValue("id", id);
    }, adminName, on ? "sign_in.method_on" : "sign_in.method_off", id.ToString());

    /// <summary>Only one of several, and only when it is off. Who was connected to it stays connected to the same issuer, should it come back.</summary>
    public Task<bool> RemoveMethodAsync(Guid id, string adminName) => ChangeAsync("delete from app.sign_in_methods where id = @id", cmd => cmd.Parameters.AddWithValue("id", id), adminName, "sign_in.method_removed", id.ToString());

    public Task<bool> TestMethodAsync(Guid id, string adminName) => ChangeAsync("update app.sign_in_methods set test_requested_at = now() where id = @id",
        cmd => cmd.Parameters.AddWithValue("id", id), adminName, "sign_in.method_tested", id.ToString());

    /// <summary>How many active people there are, and how many of them could not sign in if only these providers were left.</summary>
    public async Task<(long People, long Locked)> LockedOutAsync(string[] left)
    {
        await using var cmd = data.CreateCommand("""
            select count(*), count(*) filter (where not exists (select 1 from app.user_identities i where i.user_id = u.id and i.provider = any (@p))) from app.users u where u.status = 'active'
            """);
        cmd.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = left });
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return (r.GetInt64(0), r.GetInt64(1));
    }

    public async Task<JoinSettings> JoinAsync()
    {
        await using var cmd = data.CreateCommand("select open_registration, allowed_emails from app.sign_in_settings");
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? new JoinSettings(r.IsDBNull(0) ? null : r.GetBoolean(0), r.IsDBNull(1) ? null : r.GetFieldValue<string[]>(1)) : new JoinSettings(null, null);
    }

    public Task SaveJoinAsync(JoinSettings s, string adminName) => ChangeAsync("update app.sign_in_settings set open_registration = @o, allowed_emails = @a, updated_at = now()", cmd =>
    {
        cmd.Parameters.Add(new NpgsqlParameter("o", NpgsqlDbType.Boolean) { Value = (object?)s.Open ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("a", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = (object?)s.Addresses ?? DBNull.Value });
    }, adminName, "sign_in.who_may_join", null);

    public async Task<List<InvitationRow>> InvitationsAsync()
    {
        await using var cmd = data.CreateCommand("select id, email, name, created_at, expires_at, state from app.sign_in_invitations()");
        await using var r = await cmd.ExecuteReaderAsync();
        var list = new List<InvitationRow>();
        while (await r.ReadAsync()) list.Add(new InvitationRow(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetDateTime(3), r.GetDateTime(4), r.GetString(5)));
        return list;
    }

    /// <summary>False: this address has an account with a password already.</summary>
    public async Task<bool> InviteAsync(byte[] tokenHash, string email, string name, string adminName)
    {
        await using var conn = await data.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using var cmd = new NpgsqlCommand("select app.invite_local(@h, @e, @n)", conn, tx);
        cmd.Parameters.AddWithValue("h", tokenHash);
        cmd.Parameters.AddWithValue("e", email);
        cmd.Parameters.AddWithValue("n", name);
        Guid id;
        try { id = (Guid)(await cmd.ExecuteScalarAsync())!; }
        catch (PostgresException e) when (e.SqlState == PgErrors.UniqueViolation) { return false; }
        await Audit.WriteAsync(conn, tx, "admin", adminName, "sign_in.invited", id.ToString());
        await tx.CommitAsync();
        return true;
    }

    public async Task WithdrawAsync(Guid id, string adminName)
    {
        await using var conn = await data.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using var cmd = new NpgsqlCommand("select app.withdraw_invitation(@id)", conn, tx);
        cmd.Parameters.AddWithValue("id", id);
        if (await cmd.ExecuteScalarAsync() is not true) return;
        await Audit.WriteAsync(conn, tx, "admin", adminName, "sign_in.invitation_withdrawn", id.ToString());
        await tx.CommitAsync();
    }
}
