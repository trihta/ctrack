using Ctrack.Core;
using Npgsql;
using NpgsqlTypes;

namespace Ctrack.Api;

/// <summary>A local account as the check of a password needs it.</summary>
public sealed record LocalAccount(Guid UserId, string Email, string Name, bool Active, string Hash, DateTime PasswordSetAt, byte[]? Factor, byte[]? PendingFactor);
public sealed record SignInLink(string Kind, string Email, string Name);

/// <summary>The functions of 0033_sign_in.sql. They alone reach the tables about people's ways in.</summary>
public static class SignInSql
{
    private static NpgsqlCommand Call(NpgsqlDataSource data, string sql, params ReadOnlySpan<(string Name, object? Value, NpgsqlDbType Type)> values)
    {
        var cmd = data.CreateCommand(sql);
        foreach (var (name, value, type) in values) cmd.P(name, value, type);
        return cmd;
    }

    private const NpgsqlDbType Hash = NpgsqlDbType.Bytea, Hashes = NpgsqlDbType.Array | NpgsqlDbType.Bytea, Id = NpgsqlDbType.Uuid, Text = NpgsqlDbType.Text;

    public static async Task<Guid?> UserOfAsync(NpgsqlDataSource data, string provider, string subject)
    {
        await using var cmd = Call(data, "select app.identity_user(@p, @s)", ("p", provider, Text), ("s", subject, Text));
        return await cmd.ExecuteScalarAsync() as Guid?;
    }

    public static async Task<Guid> ResolveAsync(NpgsqlDataSource data, string provider, string subject, string email, string name, bool trusted)
    {
        await using var cmd = Call(data, "select app.resolve_user(@p, @s, @e, @n, @v)", ("p", provider, Text), ("s", subject, Text), ("e", email, Text), ("n", name, Text), ("v", trusted, NpgsqlDbType.Boolean));
        return (Guid)(await cmd.ExecuteScalarAsync())!;
    }

    /// <summary>ok, taken (it is somebody else's), other (this person has another one there), or session.</summary>
    public static async Task<string> ConnectAsync(NpgsqlDataSource data, Guid user, Guid session, string provider, string subject, string label, bool trusted)
    {
        await using var cmd = Call(data, "select app.identity_connect(@u, @i, @p, @s, @l, @v)", ("u", user, Id), ("i", session, Id), ("p", provider, Text), ("s", subject, Text), ("l", label, Text), ("v", trusted, NpgsqlDbType.Boolean));
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    /// <summary>ok, last (it is the only way in), or none.</summary>
    public static async Task<string> DisconnectAsync(NpgsqlDataSource data, Guid user, string provider, string[] working, byte[] keep)
    {
        await using var cmd = Call(data, "select app.identity_disconnect(@u, @p, @w, @k)", ("u", user, Id), ("p", provider, Text), ("w", working, NpgsqlDbType.Array | Text), ("k", keep, Hash));
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    public static async Task<bool> ProveAsync(NpgsqlDataSource data, Guid session, Guid user)
    {
        await using var cmd = Call(data, "select app.session_prove(@i, @u)", ("i", session, Id), ("u", user, Id));
        return await cmd.ExecuteScalarAsync() is true;
    }

    /// <summary>By address, or, when that is null, by person.</summary>
    public static async Task<LocalAccount?> LocalAsync(NpgsqlDataSource data, string? email, Guid? user = null)
    {
        await using var cmd = Call(data, "select user_id, email, name, active, password_hash, password_set_at, totp_sealed, totp_pending from app.local_find(@e, @u)", ("e", email, Text), ("u", user, Id));
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync()
            ? new LocalAccount(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetBoolean(3), r.GetString(4), r.GetDateTime(5), r.IsDBNull(6) ? null : r.GetFieldValue<byte[]>(6), r.IsDBNull(7) ? null : r.GetFieldValue<byte[]>(7))
            : null;
    }

    public static async Task RehashAsync(NpgsqlDataSource data, Guid user, string old, string hash)
    {
        await using var cmd = Call(data, "select app.password_rehash(@u, @o, @h)", ("u", user, Id), ("o", old, Text), ("h", hash, Text));
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task SetPasswordAsync(NpgsqlDataSource data, Guid user, string hash, byte[] keep)
    {
        await using var cmd = Call(data, "select app.password_set(@u, @h, @k)", ("u", user, Id), ("h", hash, Text), ("k", keep, Hash));
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task<bool> RecoverAsync(NpgsqlDataSource data, Guid user, byte[][] code, string hash)
    {
        await using var cmd = Call(data, "select app.password_recover(@u, @c, @h)", ("u", user, Id), ("c", code, Hashes), ("h", hash, Text));
        return await cmd.ExecuteScalarAsync() is true;
    }

    public static async Task AddLocalAsync(NpgsqlDataSource data, Guid user, string hash, byte[][] codes, byte[] keep)
    {
        await using var cmd = Call(data, "select app.local_add(@u, @h, @c, @k)", ("u", user, Id), ("h", hash, Text), ("c", codes, Hashes), ("k", keep, Hash));
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task<bool> UseCodeAsync(NpgsqlDataSource data, Guid user, byte[][] code, bool spend)
    {
        await using var cmd = Call(data, "select app.recovery_code_use(@u, @c, @s)", ("u", user, Id), ("c", code, Hashes), ("s", spend, NpgsqlDbType.Boolean));
        return await cmd.ExecuteScalarAsync() is true;
    }

    public static async Task NewCodesAsync(NpgsqlDataSource data, Guid user, byte[][] codes)
    {
        await using var cmd = Call(data, "select app.recovery_codes_new(@u, @c)", ("u", user, Id), ("c", codes, Hashes));
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task<bool> BeginFactorAsync(NpgsqlDataSource data, Guid user, byte[] secret)
    {
        await using var cmd = Call(data, "select app.totp_begin(@u, @s)", ("u", user, Id), ("s", secret, Hash));
        return await cmd.ExecuteScalarAsync() is true;
    }

    public static async Task<bool> FactorOnAsync(NpgsqlDataSource data, Guid user, byte[] pending, long step, byte[][] codes, byte[]? keep)
    {
        await using var cmd = Call(data, "select app.totp_on(@u, @p, @s, @c, @k)", ("u", user, Id), ("p", pending, Hash), ("s", step, NpgsqlDbType.Bigint), ("c", codes, Hashes), ("k", keep, Hash));
        return await cmd.ExecuteScalarAsync() is true;
    }

    public static async Task<bool> UseFactorAsync(NpgsqlDataSource data, Guid user, long step)
    {
        await using var cmd = Call(data, "select app.totp_use(@u, @s)", ("u", user, Id), ("s", step, NpgsqlDbType.Bigint));
        return await cmd.ExecuteScalarAsync() is true;
    }

    public static async Task FactorOffAsync(NpgsqlDataSource data, Guid user, byte[] keep)
    {
        await using var cmd = Call(data, "select app.totp_off(@u, @k)", ("u", user, Id), ("k", keep, Hash));
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task<SignInLink?> LinkAsync(NpgsqlDataSource data, byte[] token)
    {
        await using var cmd = Call(data, "select kind, email, coalesce(user_name, name) from app.link_find(@h)", ("h", token, Hash));
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? new SignInLink(r.GetString(0), r.GetString(1), r.GetString(2)) : null;
    }

    public static async Task<Guid?> AcceptAsync(NpgsqlDataSource data, byte[] token, string name, string hash, byte[][] codes)
    {
        await using var cmd = Call(data, "select app.link_accept(@h, @n, @p, @c)", ("h", token, Hash), ("n", name, Text), ("p", hash, Text), ("c", codes, Hashes));
        try { return await cmd.ExecuteScalarAsync() as Guid?; }
        catch (PostgresException e) when (e.SqlState == PgErrors.UniqueViolation) { return null; } // somebody with this address was faster
    }

    /// <summary>Counts a try. The seconds to wait before the next one; 0: go on.</summary>
    public static async Task<int> TryAsync(NpgsqlDataSource data, byte[][] keys, int[] free, int[] most)
    {
        await using var cmd = Call(data, "select app.sign_in_try(@k, @f, @m)", ("k", keys, Hashes), ("f", free, NpgsqlDbType.Array | NpgsqlDbType.Integer), ("m", most, NpgsqlDbType.Array | NpgsqlDbType.Integer));
        return (int)(await cmd.ExecuteScalarAsync())!;
    }

    public static async Task RightAsync(NpgsqlDataSource data, byte[][] forget, byte[][] undo)
    {
        await using var cmd = Call(data, "select app.sign_in_right(@f, @u)", ("f", forget, Hashes), ("u", undo, Hashes));
        await cmd.ExecuteNonQueryAsync();
    }
}
