using System.Security.Cryptography;
using Ctrack.Core;
using Npgsql;

namespace Ctrack.Migrator;

/// <summary>
/// The last way back in, for whoever has the server itself (docs/operations.md):
///   docker compose run --rm migrator reset-password &lt;address or number&gt; [--also-second-factor]
///   docker compose run --rm migrator invite &lt;address&gt; [name]
/// Both print a link that works once. It needs the schema owner's connection, which only this container gets: neither the app nor
/// the admin console can make a link for somebody who has an account.
/// </summary>
public static class SignInLinks
{
    public static bool Knows(string[] args) => args is ["reset-password" or "invite", ..];

    public static async Task<int> RunAsync(string connectionString, string? domain, string[] args, TextWriter say, TextWriter wrong)
    {
        var clear = args.Contains("--also-second-factor");
        var words = args.Where(a => a != "--also-second-factor").ToArray();
        if (words.Length < 2 || words[0] == "reset-password" && words.Length > 2 || words.Any(w => w.StartsWith('-')) || clear && words[0] == "invite")
        {
            await wrong.WriteLineAsync("Use: reset-password <address or number> [--also-second-factor]   or: invite <address> [name]");
            return 2;
        }
        await using var data = NpgsqlDataSource.Create(connectionString);
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var link = $"https://{(string.IsNullOrWhiteSpace(domain) ? "your-domain" : domain)}/welcome#{token}";
        var done = words[0] == "invite" ? await InviteAsync(data, PairingCode.Hash(token), words[1].Trim().ToLowerInvariant(), string.Join(' ', words[2..]), say, wrong)
            : await ResetAsync(data, PairingCode.Hash(token), words[1].Trim(), clear, say, wrong);
        if (!done) return 1;
        await say.WriteLineAsync($"\n  {link}\n\nIt works once, for {(words[0] == "invite" ? "7 days" : "1 day")}. Send it in a way only this person can read.");
        return 0;
    }

    private static async Task<bool> InviteAsync(NpgsqlDataSource data, byte[] hash, string email, string name, TextWriter say, TextWriter wrong)
    {
        if (email.IndexOf('@') <= 0 || email.EndsWith('@')) { await wrong.WriteLineAsync("That is not an e-mail address."); return false; }
        await using var conn = await data.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand("select app.invite_local(@h, @e, @n)", conn, tx))
        {
            cmd.Parameters.AddWithValue("h", hash);
            cmd.Parameters.AddWithValue("e", email);
            cmd.Parameters.AddWithValue("n", name);
            try { await cmd.ExecuteNonQueryAsync(); }
            catch (PostgresException e) when (e.SqlState == PgErrors.UniqueViolation) { await wrong.WriteLineAsync("This address has an account with a password already."); return false; }
        }
        // On a new server without any provider the first person comes in this way.
        await using (var on = new NpgsqlCommand("""
            insert into app.sign_in_methods (kind, name, position, enabled, settings) values ('local', 'Password', 100, true, '{"secondFactor": "optional"}')
            on conflict (kind) where kind in ('google', 'entra', 'local') do nothing
            """, conn, tx))
            if (await on.ExecuteNonQueryAsync() > 0) await say.WriteLineAsync("Signing in with a password was not set up yet and has been switched on.");
        await using (var off = new NpgsqlCommand("select not enabled from app.sign_in_methods where kind = 'local'", conn, tx))
            if (await off.ExecuteScalarAsync() is true) await say.WriteLineAsync("Signing in with a password is switched off: switch it on in the admin console before the link is used.");
        await Audit.WriteAsync(conn, tx, "system", "server", "sign_in.invited");
        await tx.CommitAsync();
        await say.WriteLineAsync("The link for the new account:");
        return true;
    }

    private static async Task<bool> ResetAsync(NpgsqlDataSource data, byte[] hash, string who, bool clear, TextWriter say, TextWriter wrong)
    {
        await using var conn = await data.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        // By the address they sign in with; else by an address a provider has confirmed; else by number. An address nobody confirmed
        // decides nothing: anybody can claim one.
        var found = new List<(Guid Id, string Email, string Name)>();
        await using (var cmd = new NpgsqlCommand("""
            select u.id, coalesce(l.email, u.email), u.display_name, l.email is not null and lower(l.email) = lower(@w) as own
            from app.users u left join app.local_accounts l on l.user_id = u.id
            where u.status = 'active' and (lower(l.email) = lower(@w) or (l.user_id is null and u.email_verified and lower(u.email) = lower(@w)) or u.id::text = lower(@w))
            order by own desc
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("w", who);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                if (found.Count == 0 || !r.GetBoolean(3)) found.Add((r.GetGuid(0), r.GetString(1), r.GetString(2)));
                if (r.GetBoolean(3)) break;
            }
        }
        if (found.Count != 1)
        {
            await wrong.WriteLineAsync(found.Count == 0 ? "Nobody active signs in with this address. The numbers of people are in app.users (docs/operations.md)." : "Several accounts have this address. Use the number of the right one:");
            foreach (var f in found) await wrong.WriteLineAsync($"  {f.Id}  {f.Name}");
            return false;
        }
        var (id, email, name) = found[0];
        if (email.Length < 3) { await wrong.WriteLineAsync("This account has no address to sign in with."); return false; }
        await using (var add = new NpgsqlCommand("""
            update app.sign_in_links set withdrawn_at = now() where user_id = @u and used_at is null and withdrawn_at is null;
            insert into app.sign_in_links (token_hash, kind, email, name, user_id, clear_second_factor, expires_at) values (@h, 'reset', @e, @n, @u, @c, now() + interval '1 day')
            """, conn, tx))
        {
            add.Parameters.AddWithValue("u", id);
            add.Parameters.AddWithValue("h", hash);
            add.Parameters.AddWithValue("e", email);
            add.Parameters.AddWithValue("n", name);
            add.Parameters.AddWithValue("c", clear);
            await add.ExecuteNonQueryAsync();
        }
        await Audit.WriteAsync(conn, tx, "system", "server", "sign_in.reset_link", id.ToString());
        await tx.CommitAsync();
        await say.WriteLineAsync($"{name} can set a new password{(clear ? ", and the second factor will be switched off" : "")}. All their sessions end then, and they are told that this was done. The link:");
        return true;
    }
}
