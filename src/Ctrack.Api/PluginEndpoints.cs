using Ctrack.Core;
using Ctrack.Plugins;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <param name="Allow">What the person saw and agreed to. It must be what the plugin asks for now.</param>
public sealed record PluginOnBody(string[]? Allow);

/// <summary>The plugins the admin has installed, and switching them on for oneself. docs/plugins.md</summary>
public static class PluginEndpoints
{
    public static void MapPluginEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/plugins").RequireAuthorization();

        api.MapGet("", (HttpContext ctx, Db db) => Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), async (c, t) =>
        {
            var rows = await Cmd(c, t, """
                select p.id, m.allowed, m.since from app.plugins p left join app.plugin_people m on m.plugin = p.id and m.user_id = app.current_user_id() where p.state = 'on'
                """).RowsAsync();
            return Results.Ok(from p in Plugin.All
                              join r in rows on p.Id equals (string)r["id"]!
                              let allowed = r["allowed"] as string[]
                              select new
                              {
                                  p.Id, p.Name, p.About, p.May, p.Hosts, storage = p.Storage?.Why, p.RunsOn, p.ToTry, on = allowed is not null, since = r["since"],
                                  // It got more rights with an update: they don't count until the person has seen them.
                                  asks = allowed is null ? [] : p.May.Except(allowed).ToArray(),
                              });
        })));

        api.MapPut("/{id}", (string id, PluginOnBody b, HttpContext ctx, Db db) => Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), async (c, t) =>
        {
            if (Plugin.Find(id) is not { } p || await Cmd(c, t, "select 1 from app.plugins where id = @id and state = 'on'").P("id", id, NpgsqlDbType.Text).ExecuteScalarAsync() is null) return Results.NotFound();
            if (b.Allow is null || !b.Allow.ToHashSet().SetEquals(p.May)) return Results.Conflict("The plugin has changed. Look at what it may do and switch it on again.");
            await Cmd(c, t, "insert into app.plugin_people (plugin, allowed) values (@id, @a) on conflict (user_id, plugin) do update set allowed = excluded.allowed, since = now()")
                .P("id", id, NpgsqlDbType.Text).P("a", p.May, NpgsqlDbType.Array | NpgsqlDbType.Text).ExecuteNonQueryAsync();
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "plugin.on", id);
            return Results.NoContent();
        })));

        api.MapDelete("/{id}", (string id, HttpContext ctx, Db db) => Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), async (c, t) =>
        {
            if (await Cmd(c, t, "delete from app.plugin_people where plugin = @id and user_id = app.current_user_id()").P("id", id, NpgsqlDbType.Text).ExecuteNonQueryAsync() == 0) return Results.NotFound();
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "plugin.off", id);
            return Results.NoContent();
        })));
    }
}
