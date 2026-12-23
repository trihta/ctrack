using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Ctrack.Api;

/// <summary>Small helpers that keep endpoint code to SQL and parameters.</summary>
public static class Sql
{
    public static NpgsqlCommand Cmd(NpgsqlConnection conn, NpgsqlTransaction tx, string sql) => new(sql, conn, tx);

    /// <summary>Adds a typed parameter; null becomes SQL NULL.</summary>
    public static NpgsqlCommand P(this NpgsqlCommand cmd, string name, object? value, NpgsqlDbType type)
    {
        cmd.Parameters.Add(new NpgsqlParameter(name, type) { Value = value ?? DBNull.Value });
        return cmd;
    }

    /// <summary>Reads all rows as dictionaries keyed by column name (write SQL aliases in camelCase).</summary>
    public static async Task<List<Dictionary<string, object?>>> RowsAsync(this NpgsqlCommand cmd)
    {
        await using var r = await cmd.ExecuteReaderAsync();
        var rows = new List<Dictionary<string, object?>>();
        while (await r.ReadAsync())
        {
            var row = new Dictionary<string, object?>(r.FieldCount);
            for (var i = 0; i < r.FieldCount; i++)
            {
                row[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetDataTypeName(i) switch
                {
                    "date" => r.GetFieldValue<DateOnly>(i),
                    "jsonb" or "json" => JsonDocument.Parse(r.GetString(i)).RootElement.Clone(),
                    _ => r.GetValue(i),
                };
            }
            rows.Add(row);
        }
        return rows;
    }

    public static async Task<Dictionary<string, object?>?> RowAsync(this NpgsqlCommand cmd) =>
        (await cmd.RowsAsync()).FirstOrDefault();

    /// <summary>Today where the person is: the transaction has their time zone.</summary>
    public static async Task<DateOnly> TodayAsync(NpgsqlConnection conn, NpgsqlTransaction tx)
    {
        await using var cmd = Cmd(conn, tx, "select current_date");
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return r.GetFieldValue<DateOnly>(0);
    }

    /// <summary>May the current user put a record into this community? Only its own members may (viewers read only).</summary>
    public static async Task<bool> CanShareWithAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid? community) =>
        community is null || await Cmd(conn, tx, "select coalesce(app.community_role(@c) in ('owner', 'admin', 'member'), false)")
            .P("c", community, NpgsqlDbType.Uuid).ExecuteScalarAsync() is true;
}
