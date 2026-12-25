using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Ctrack.Core;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

public sealed record CommunityBody(string Name);
public sealed record CommunityLinkBody(string? Role);
public sealed record InviteBody(string Email, string? Role);
public sealed record RoleBody(string Role);
/// <param name="Kind">account, category, payee, location, location-type, item, product, planned, shopping, shopping-list, project, document, forecast or cost-centre.</param>
public sealed record HandOverBody(string Kind, Guid RecordId);
public sealed record NewOwnerBody(Guid UserId);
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

    private static async Task<Dictionary<string, object?>> OwnedAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid id) =>
        (await Cmd(c, t, """
            select (select count(*) from app.accounts where community_id = @id and owner_id is null) as accounts,
                   (select count(*) from app.recurring_costs where community_id = @id and owner_id is null and active) as planned,
                   (select count(*) from app.items where community_id = @id and owner_id is null) as assets,
                   (select count(*) from app.products where community_id = @id and owner_id is null) as items,
                   (select count(*) from app.projects where community_id = @id and owner_id is null) as projects,
                   (select count(*) from app.documents where community_id = @id and owner_id is null) as documents,
                   (select count(*) from app.forecasts where community_id = @id and owner_id is null) as forecasts,
                   (select count(*) from app.cost_centres where community_id = @id and owner_id is null) as "costCentres",
                   (select count(*) from app.categories where community_id = @id and owner_id is null)
                     + (select count(*) from app.payees where community_id = @id and owner_id is null)
                     + (select count(*) from app.locations where community_id = @id and owner_id is null)
                     + (select count(*) from app.location_types where community_id = @id and owner_id is null)
                     + (select count(*) from app.shopping_lists where community_id = @id and owner_id is null)
                     + (select count(*) from app.shopping_items where community_id = @id and owner_id is null and list_id is null and done_at is null) as lists
            """).P("id", id, NpgsqlDbType.Uuid).RowAsync())!;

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

        // What the community itself owns: shown before it is deleted. Counts only what the caller may see (its owner sees all).
        api.MapGet("/communities/{id:guid}/owned", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await OwnedAsync(c, t, id))));

        // Deleting takes everything the community owns with it, so it must be confirmed when there is something.
        api.MapDelete("/communities/{id:guid}", (Guid id, bool? withEverything, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var owned = await OwnedAsync(c, t, id);
            var role = await Cmd(c, t, "select app.community_role(@id)").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync();
            if (role is not "owner") return Results.NotFound();
            if (withEverything != true && owned.Values.Any(n => n is long and > 0L)) return Results.Conflict("The community still owns records. Confirm that they are also to be deleted.");
            await Cmd(c, t, "select app.delete_community(@id)").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync();
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "community.delete", id.ToString());
            return Results.NoContent();
        }));

        // The owner passes the community on and stays as an admin.
        api.MapPut("/communities/{id:guid}/owner", (Guid id, NewOwnerBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var done = await Cmd(c, t, "select app.pass_on_community(@id, @user)").P("id", id, NpgsqlDbType.Uuid).P("user", b.UserId, NpgsqlDbType.Uuid).ExecuteScalarAsync();
            if (done is not true) return Results.BadRequest("Select another member of the community");
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "community.owner", id.ToString(), new { b.UserId });
            return Results.NoContent();
        }));

        // Gives one of the caller's own records to the community, for good.
        api.MapPost("/communities/{id:guid}/hand-over", (Guid id, HandOverBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var done = await Cmd(c, t, "select app.hand_over(@kind, @record, @id)")
                .P("kind", b.Kind, NpgsqlDbType.Text).P("record", b.RecordId, NpgsqlDbType.Uuid).P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync();
            if (done is not true) return Results.NotFound();
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "community.handover", b.RecordId.ToString(), new { b.Kind, communityId = id });
            return Results.NoContent();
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

        // By link: for somebody whose address nobody has confirmed. The secret is given out once, and comes back only in a body.
        api.MapPost("/communities/{id:guid}/links", (Guid id, CommunityLinkBody b, HttpContext ctx, Db db) =>
        {
            if (!InviteRoles.Contains(b.Role ?? "")) return Task.FromResult(Results.BadRequest("Role must be admin, member or viewer"));
            var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            ctx.Response.Headers.CacheControl = "no-store";
            return Run(ctx, db, async (c, t) =>
            {
                var link = await Cmd(c, t, "select app.community_link_make(@c, @r, @h)").P("c", id, NpgsqlDbType.Uuid).P("r", b.Role, NpgsqlDbType.Text).P("h", PairingCode.Hash(token), NpgsqlDbType.Bytea).ExecuteScalarAsync();
                await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "community.link", id.ToString());
                return Results.Ok(new { id = link, token });
            });
        });

        api.MapGet("/communities/{id:guid}/links", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select l.id, l.role, coalesce(nullif(u.display_name, ''), u.email) as "madeBy", l.expires_at as "expiresAt", l.opened_at as "openedAt"
                from app.community_links l join app.users u on u.id = l.made_by
                where l.community_id = @id and l.used_at is null and l.withdrawn_at is null and l.expires_at > now() and (l.opened_at is null or l.opened_at > now() - interval '1 hour')
                order by l.created_at desc
                """).P("id", id, NpgsqlDbType.Uuid).RowsAsync())));

        api.MapDelete("/community-links/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            if (await Cmd(c, t, "select app.community_link_withdraw(@id)").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() is not Guid community) return Results.NotFound();
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "community.link_withdrawn", community.ToString());
            return Results.NoContent();
        }));

        const string over = "This link is no longer valid. A link can be used once within 7 days, and expires one hour after it is first opened. Request a new link.";
        api.MapPost("/community-links/look", async (LinkBody b, HttpContext ctx, Db db, SignInTries tries) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            if (await tries.PersonAsync(ctx.User.UserId()) is > 0 and var wait) return SignInEndpoints.Wait(ctx, wait);
            if (SignInEndpoints.Token(b.Token) is not { } token) return Results.BadRequest(over);
            return await Run(ctx, db, async (c, t) => await Cmd(c, t, """
                select community_id as "communityId", community, invited_by as "invitedBy", role, member from app.community_link_look(@h)
                """).P("h", token, NpgsqlDbType.Bytea).RowAsync() is { } found ? Results.Ok(found) : Results.BadRequest(over));
        });
        api.MapPost("/community-links/join", async (LinkBody b, HttpContext ctx, Db db, SignInTries tries) =>
        {
            if (await tries.PersonAsync(ctx.User.UserId()) is > 0 and var wait) return SignInEndpoints.Wait(ctx, wait);
            if (SignInEndpoints.Token(b.Token) is not { } token) return Results.BadRequest(over);
            return await Run(ctx, db, async (c, t) =>
            {
                if (await Cmd(c, t, "select app.community_link_join(@h)").P("h", token, NpgsqlDbType.Bytea).ExecuteScalarAsync() is not Guid community) return Results.BadRequest(over);
                await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "community.join", community.ToString());
                return Results.Ok(new { communityId = community });
            });
        });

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
        // Only its owner, like every record; for an account a community owns, that community's owner and admins set the role.
        api.MapPut("/accounts/{id:guid}/community", (Guid id, AccountCommunityBody b, HttpContext ctx, Db db) =>
        {
            var role = b.Role ?? "contributor";
            if (!AccountCommunityRoles.Contains(role)) return Task.FromResult(Results.BadRequest("Role must be manager, contributor or viewer"));
            return Run(ctx, db, async (c, t) =>
            {
                var n = await Cmd(c, t, "update app.accounts set community_id = @c, community_role = @r where id = @id and app.member_role(id) = 'owner'")
                    .P("c", b.CommunityId, NpgsqlDbType.Uuid).P("r", role, NpgsqlDbType.Text).P("id", id, NpgsqlDbType.Uuid)
                    .ExecuteNonQueryAsync();
                if (n > 0) await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "account.community", id.ToString(), new { b.CommunityId, role });
                return n == 0 ? Results.NotFound() : Results.NoContent();
            });
        });
    }
}
