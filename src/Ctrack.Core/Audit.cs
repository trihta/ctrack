using System.Text.Json;
using Npgsql;

namespace Ctrack.Core;

public static class Audit
{
    public static async Task WriteAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, string actorKind, string actor, string action,
        string? target = null, object? meta = null, CancellationToken ct = default)
    {
        await using var cmd = new NpgsqlCommand(
            "insert into app.audit_log (actor_kind, actor, action, target, meta) values (@k, @a, @x, @t, @m::jsonb)", conn, tx);
        cmd.Parameters.AddWithValue("k", actorKind);
        cmd.Parameters.AddWithValue("a", actor);
        cmd.Parameters.AddWithValue("x", action);
        cmd.Parameters.AddWithValue("t", (object?)target ?? DBNull.Value).NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text;
        cmd.Parameters.AddWithValue("m", JsonSerializer.Serialize(meta ?? new { }));
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
