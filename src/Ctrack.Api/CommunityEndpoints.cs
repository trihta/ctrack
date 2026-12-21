using Ctrack.Core;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

public sealed record CommunityBody(string Name);
public sealed record InviteBody(string Email, string? Role);
public sealed record RoleBody(string Role);
public sealed record AccountCommunityBody(Guid? CommunityId, string? Role);

/// <summary>
/// Communities (households): invite by email, accept after signing in with that email, then share
/// accounts and records with the whole community. Rules are enforced by row-level security (0006).
/// </summary>
public static class CommunityEndpoints
{
    private static readonly HashSet<string> InviteRoles = ["admin", "member", "viewer"];
    private static readonly HashSet<string> AccountCommunityRoles = ["manager", "contributor", "viewer"];

    private static Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) =>
        Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), work));

    public static void MapCommunityEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapGet("/communities", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select co.id, co.name, app.community_role(co.id) as "myRole", co.created_at as "createdAt",
                       (select coalesce(json_agg(json_build_object('userId', m.user_id, 'name', u.display_name,
                                                                   'email', u.email, 'role', m.role) order by m.joined_at), '[]')
                        from app.community_members m join app.users u on u.id = m.user_id
                        where m.community_id = co.id) as members
                from app.communities co
                where app.community_role(co.id) is not null
                order by co.name
                """).RowsAsync())));

        api.MapPost("/communities", (CommunityBody b, HttpContext ctx, Db db) =>
        {
            if (string.IsNullOrWhiteSpace(b.Name)) return Task.FromResult(Results.BadRequest("Name is required"));
            return Run(ctx, db, async (c, t) =>
            {
                var id = await Cmd(c, t, "insert into app.communities (name) values (@n) returning id")
                    .P("n", b.Name.Trim(), NpgsqlDbType.Text).ExecuteScalarAsync();
                await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "community.create", id?.ToString());
                return Results.Created($"/api/communities/{id}", new { id });
            });
        });

        api.MapPut("/communities/{id:guid}", (Guid id, CommunityBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "update app.communities set name = @n where id = @id")
                .P("n", b.Name.Trim(), NpgsqlDbType.Text).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        api.MapDelete("/communities/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "delete from app.communities where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            if (n > 0) await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "community.delete", id.ToString());
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        // ---------- invitations ----------
        api.MapPost("/communities/{id:guid}/invites", (Guid id, InviteBody b, HttpContext ctx, Db db) =>
        {
            var role = b.Role ?? "member";
            if (!InviteRoles.Contains(role)) return Task.FromResult(Results.BadRequest("Role must be admin, member or viewer"));
            if (string.IsNullOrWhiteSpace(b.Email) || !b.Email.Contains('@')) return Task.FromResult(Results.BadRequest("A valid email is required"));
            return Run(ctx, db, async (c, t) =>
            {
                var inviteId = await Cmd(c, t, "insert into app.community_invites (community_id, email, role) values (@c, @e, @r) returning id")
                    .P("c", id, NpgsqlDbType.Uuid).P("e", b.Email.Trim(), NpgsqlDbType.Text).P("r", role, NpgsqlDbType.Text)
                    .ExecuteScalarAsync();
                await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "community.invite", id.ToString(), new { role });
                return Results.Created($"/api/invites/{inviteId}", new { id = inviteId });
            });
        });

        api.MapGet("/communities/{id:guid}/invites", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select id, email, role, created_at as "createdAt", expires_at as "expiresAt", accepted_at as "acceptedAt", declined_at as "declinedAt"
                from app.community_invites where community_id = @id order by created_at desc
                """).P("id", id, NpgsqlDbType.Uuid).RowsAsync())));

        api.MapDelete("/invites/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "delete from app.community_invites where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        // Invitations addressed to me.
        api.MapGet("/invitations", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select id, community_id as "communityId", community_name as "communityName", role,
                       invited_by as "invitedBy", expires_at as "expiresAt"
                from app.my_invitations()
                """).RowsAsync())));

        api.MapPost("/invitations/{id:guid}/accept", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var community = await Cmd(c, t, "select app.accept_invite(@id)").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync();
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "community.join", community?.ToString());
            return Results.Ok(new { communityId = community });
        }));

        api.MapPost("/invitations/{id:guid}/decline", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            await Cmd(c, t, "select app.decline_invite(@id)").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return Results.NoContent();
        }));

        // ---------- members ----------
        api.MapPut("/communities/{id:guid}/members/{userId:guid}", (Guid id, Guid userId, RoleBody b, HttpContext ctx, Db db) =>
        {
            if (!InviteRoles.Contains(b.Role)) return Task.FromResult(Results.BadRequest("Role must be admin, member or viewer"));
            return Run(ctx, db, async (c, t) =>
            {
                var n = await Cmd(c, t, "update app.community_members set role = @r where community_id = @c and user_id = @u")
                    .P("r", b.Role, NpgsqlDbType.Text).P("c", id, NpgsqlDbType.Uuid).P("u", userId, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                if (n > 0) await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "community.member.role", id.ToString(), new { userId, b.Role });
                return n == 0 ? Results.NotFound() : Results.NoContent();
            });
        });

        // Admins remove members; any member except the owner can remove themselves (leave).
        api.MapDelete("/communities/{id:guid}/members/{userId:guid}", (Guid id, Guid userId, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "delete from app.community_members where community_id = @c and user_id = @u")
                .P("c", id, NpgsqlDbType.Uuid).P("u", userId, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            if (n > 0) await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "community.member.remove", id.ToString(), new { userId });
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        // ---------- share an account with a community ----------
        api.MapPut("/accounts/{id:guid}/community", (Guid id, AccountCommunityBody b, HttpContext ctx, Db db) =>
        {
            var role = b.Role ?? "contributor";
            if (!AccountCommunityRoles.Contains(role)) return Task.FromResult(Results.BadRequest("Role must be manager, contributor or viewer"));
            return Run(ctx, db, async (c, t) =>
            {
                var n = await Cmd(c, t, "update app.accounts set community_id = @c, community_role = @r where id = @id")
                    .P("c", b.CommunityId, NpgsqlDbType.Uuid).P("r", role, NpgsqlDbType.Text).P("id", id, NpgsqlDbType.Uuid)
                    .ExecuteNonQueryAsync();
                if (n > 0) await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "account.community", id.ToString(), new { b.CommunityId, role });
                return n == 0 ? Results.NotFound() : Results.NoContent();
            });
        });
    }
}
