using Npgsql;
using NpgsqlTypes;

namespace Ctrack.Core;

/// <summary>
/// Asks the program on a person's own computer (src/Ctrack.BankAgent). It fetches questions, because nothing listens at home; so a question is a
/// row that waits here for its answer. "away" when the computer hasn't been heard of or doesn't answer.
/// </summary>
public sealed class BankRelay(Db db)
{
    /// <summary>The program asks at least every half minute.</summary>
    public static readonly TimeSpan Silence = TimeSpan.FromSeconds(90);
    public TimeSpan Look { get; init; } = TimeSpan.FromMilliseconds(400);

    public async Task<(int Status, string Text)> AskAsync(Guid person, string what, string body, CancellationToken ct)
    {
        var id = await db.AsUserAsync(person, async (c, t) =>
        {
            await using var there = new NpgsqlCommand("select last_seen_at > now() - @s from app.bank_agents where user_id = app.current_user_id() and paired_at is not null", c, t);
            there.Parameters.AddWithValue("s", Silence);
            if (await there.ExecuteScalarAsync(ct) is not { } seen) throw new BankPluginException("gone");
            if (seen is not true) throw new BankPluginException("away");
            await using var ask = new NpgsqlCommand("insert into app.bank_questions (what, body) values (@w, @b) returning id", c, t);
            ask.Parameters.AddWithValue("w", what);
            ask.Parameters.Add(new NpgsqlParameter("b", NpgsqlDbType.Jsonb) { Value = body });
            return (Guid)(await ask.ExecuteScalarAsync(ct))!;
        }, ct);
        // A bank can take a while to give a year of payments; anything else is quick, and somebody looks at a page.
        var until = DateTime.UtcNow + (what == "read" ? TimeSpan.FromMinutes(4) : TimeSpan.FromSeconds(100));
        try
        {
            while (DateTime.UtcNow < until)
            {
                await Task.Delay(Look, ct);
                if (await db.AsUserAsync(person, async (c, t) =>
                {
                    await using var look = new NpgsqlCommand("select status, answer from app.bank_questions where id = @id and status is not null", c, t);
                    look.Parameters.AddWithValue("id", id);
                    await using var r = await look.ExecuteReaderAsync(ct);
                    return await r.ReadAsync(ct) ? (r.GetInt32(0), r.IsDBNull(1) ? "" : r.GetString(1)) : ((int, string)?)null;
                }, ct) is { } answer) return answer;
            }
            throw new BankPluginException("away");
        }
        finally
        {
            // The answer holds what the bank said: not a moment longer than needed, also when nobody waits any more.
            await db.AsUserAsync(person, async (c, t) =>
            {
                await using var gone = new NpgsqlCommand("delete from app.bank_questions where id = @id", c, t);
                gone.Parameters.AddWithValue("id", id);
                return await gone.ExecuteNonQueryAsync();
            }, CancellationToken.None);
        }
    }
}
