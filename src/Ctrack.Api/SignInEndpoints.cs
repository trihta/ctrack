using System.Globalization;
using System.Security.Cryptography;
using Ctrack.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

public sealed record PasswordSignIn(string? Email, string? Password, bool Replace = false);
public sealed record CodeBody(string? Code);
public sealed record RecoverBody(string? Email, string? Code, string? Password);
public sealed record LinkBody(string? Token);
public sealed record AcceptLinkBody(string? Token, string? Name, string? Password, bool Replace = false);
public sealed record ConfirmBody(string? Password, string? Code);
public sealed record DeleteAccountBody(string? Confirm, string? Language = null);
public sealed record ResetDataBody(string? Confirm, string? Language = null);
public sealed record NewPasswordBody(string? Password);
public sealed record DisconnectBody(string? Provider);
public sealed record EndSessionsBody(Guid? Id);

/// <summary>
/// Signing in (/auth, for anybody) and what people change about it in their profile (/api/sign-in, signed in; the changes only
/// shortly after they have shown that it is them). See docs/auth.md.
/// </summary>
public static class SignInEndpoints
{
    // One answer for a wrong password, an address nobody has, and a disabled account.
    private const string Wrong = "The email address or password is incorrect.";
    private const string WrongCode = "The code is incorrect or has already been used.";
    private const string LinkOver = "This link is no longer valid. A link can be used once within 7 days, and expires one hour after it is first opened. Request a new link.";
    private const string SomebodyElse = "Another user is signed in in this browser. If you continue, that user will be signed out.";
    private const string OtherKey = "Passwords cannot be verified because the encryption key on the server has changed. Your password is not affected. Contact the server administrator.";
    private const string Busy = "The server is busy. Try again shortly.";

    public static void MapSignInEndpoints(this WebApplication app)
    {
        // What the sign-in page shows.
        app.MapGet("/auth/methods", (SignInMethods methods, IConfiguration config, IHostEnvironment env) => Results.Ok(new
        {
            methods = methods.Now.Where(m => m.Kind is OpenIdKind).Select(m => new { id = m.Scheme, kind = m.Kind.Id, name = m.Name, host = m.Host }),
            password = methods.Local?.Name,
            dev = LedgerExtras.DevSignInEnabled(config, env),
            demoMinutes = Demo.Minutes(config),
        }));

        // How the app looks before anybody has signed in. Without a database the app shows English.
        app.MapGet("/auth/look", async (NpgsqlDataSource data) =>
        {
            await using var cmd = data.CreateCommand("select language, language_forced from app.system_settings");
            await using var r = await cmd.ExecuteReaderAsync();
            await r.ReadAsync();
            return Results.Ok(new { language = r.GetString(0), forced = r.GetBoolean(1) });
        });

        app.MapGet("/auth/login/{method}", async (string method, string? returnUrl, HttpContext ctx, SignInMethods methods) =>
        {
            if (methods.Find(method) is not { Kind: OpenIdKind }) return Results.NotFound();
            // Signed in already: a link that somebody sent doesn't put another person in one's place. To change, sign out first.
            if (await Sessions.WhoAsync(ctx) is not null) return Results.Redirect(SignIn.LocalAddress(returnUrl));
            var asked = new AuthenticationProperties { RedirectUri = SignIn.LocalAddress(returnUrl) };
            return await OpenIdSignIn.AskAsync(ctx, method, asked) is null ? Results.Redirect("/?signin_error=unreachable") : Results.Empty;
        });

        var local = app.MapGroup("/auth/local").AddEndpointFilter(async (ctx, next) =>
        {
            ctx.HttpContext.Response.Headers.CacheControl = "no-store";
            if (ctx.HttpContext.RequestServices.GetRequiredService<SignInMethods>().Local is null) return Results.NotFound("Password sign-in is turned off on this server.");
            if (ctx.HttpContext.RequestServices.GetRequiredService<SignInMethods>().OtherPasswordKey) return Results.Text(OtherKey, statusCode: StatusCodes.Status503ServiceUnavailable);
            try { return await next(ctx); }
            catch (WrongKeyException) { return Results.Text(OtherKey, statusCode: StatusCodes.Status503ServiceUnavailable); }
            catch (TooBusyException) { return Results.Text(Busy, statusCode: StatusCodes.Status503ServiceUnavailable); }
        });

        local.MapPost("/sign-in", async (PasswordSignIn b, HttpContext ctx, LocalSignIn signIn) => await signIn.PasswordAsync(ctx, b.Email, b.Password, b.Replace));
        local.MapPost("/code", async (CodeBody b, HttpContext ctx, LocalSignIn signIn) => await signIn.CodeAsync(ctx, b.Code));
        local.MapPost("/set-up", async (HttpContext ctx, LocalSignIn signIn, NpgsqlDataSource data) =>
            await signIn.PendingAsync(ctx, "set-up") is { } a ? await signIn.BeginFactorAsync(ctx, a) : Results.BadRequest(LocalSignIn.StartAgain));
        local.MapPost("/set-up/confirm", async (CodeBody b, HttpContext ctx, LocalSignIn signIn, Sessions sessions, SignInMethods methods) =>
        {
            if (await signIn.PendingAsync(ctx, "set-up") is not { } a) return Results.BadRequest(LocalSignIn.StartAgain);
            var (codes, problem) = await signIn.ConfirmFactorAsync(ctx, a, b.Code, null);
            if (codes is null) return problem!;
            await signIn.DoneAsync(ctx, a);
            return Results.Ok(new { codes });
        });

        // Forgotten: a recovery code and a new password. Nobody is signed in by it: the second factor is still asked for afterwards.
        local.MapPost("/recover", async (RecoverBody b, HttpContext ctx, NpgsqlDataSource data, SignInTries tries, SignInKeys keys, Passwords passwords, Sessions sessions) =>
        {
            const string no = "The email address or recovery code is incorrect.";
            if (PasswordRules.Problem(b.Password, b.Email ?? "") is { } problem) return Results.BadRequest(problem);
            if (PasswordRules.Address(b.Email) is not { } email) return Results.BadRequest(no);
            var (wait, right, _) = await tries.BeginAsync(ctx, "code", email);
            if (wait > 0) return Wait(ctx, wait);
            var account = await SignInSql.LocalAsync(data, email);
            var code = keys.CodeHashes(account?.UserId ?? Guid.Empty, OneTimeCode.Recovery(b.Code));
            if (!await SignInSql.UseCodeAsync(data, account?.UserId ?? Guid.Empty, code, spend: false) || account is not { Active: true }) return Results.BadRequest(no);
            if (PasswordRules.Problem(b.Password, account.Name, account.Email) is { } own) return Results.BadRequest(own); // the code is still good
            var hash = await passwords.HashAsync(b.Password!, ctx.RequestAborted);
            if (!await SignInSql.RecoverAsync(data, account.UserId, code, hash)) return Results.BadRequest(no);
            sessions.Forget(account.UserId);
            await right();
            return Results.NoContent();
        });

        // Links from an invitation or from the server's command. The secret comes in the body: it stands behind the # in the address.
        local.MapPost("/link", async (LinkBody b, HttpContext ctx, NpgsqlDataSource data, SignInTries tries) =>
        {
            if (await tries.NetworkAsync(ctx) is > 0 and var wait) return Wait(ctx, wait);
            return Token(b.Token) is { } token && await SignInSql.LinkAsync(data, token) is { } link
                ? Results.Ok(new { kind = link.Kind, email = link.Email, name = link.Name, signedInAs = await Sessions.WhoAsync(ctx) is { } w ? w.FindFirst("name")?.Value is { Length: > 0 } n ? n : w.FindFirst("email")?.Value : null }) : Results.BadRequest(LinkOver);
        });
        local.MapPost("/link/accept", async (AcceptLinkBody b, HttpContext ctx, NpgsqlDataSource data, SignInTries tries, SignInKeys keys, Passwords passwords, Sessions sessions, LocalSignIn signIn) =>
        {
            if (await tries.NetworkAsync(ctx) is > 0 and var wait) return Wait(ctx, wait);
            if (Token(b.Token) is not { } token || await SignInSql.LinkAsync(data, token) is not { } link) return Results.BadRequest(LinkOver);
            if (!b.Replace && await Sessions.WhoAsync(ctx) is not null) return Results.Text(SomebodyElse, statusCode: StatusCodes.Status409Conflict);
            var name = link.Kind == "invite" ? (b.Name ?? "").Trim() : link.Name;
            if (link.Kind == "invite" && (name.Length is 0 or > 300 || name.Any(char.IsControl))) return Results.BadRequest("Enter your name.");
            if (PasswordRules.Problem(b.Password, name, link.Email) is { } problem) return Results.BadRequest(problem);
            var hash = await passwords.HashAsync(b.Password!, ctx.RequestAborted);
            // The codes belong to the person, whose number is known only once the link is used: they are stored right after.
            if (await SignInSql.AcceptAsync(data, token, name, hash, []) is not { } user) return Results.BadRequest(LinkOver);
            sessions.Forget(user);
            var codes = await signIn.NewCodesAsync(user);
            var account = (await SignInSql.LocalAsync(data, null, user))!;
            return Results.Ok(new { codes, next = await signIn.NextAsync(ctx, account) });
        });

        MapProfile(app.MapGroup("/api/sign-in").RequireAuthorization());
    }

    private static void MapProfile(RouteGroupBuilder api)
    {
        api.AddEndpointFilter(async (ctx, next) =>
        {
            ctx.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(ctx); }
            catch (WrongKeyException) { return Results.Text(OtherKey, statusCode: StatusCodes.Status503ServiceUnavailable); }
            catch (TooBusyException) { return Results.Text(Busy, statusCode: StatusCodes.Status503ServiceUnavailable); }
        });

        api.MapGet("", async (HttpContext ctx, Db db, SignInMethods methods, Sessions sessions) =>
        {
            if (await sessions.CurrentAsync(ctx.User) is not { } session) return Results.Unauthorized();
            return await db.AsUserAsync(ctx.User.UserId(), async (c, t) =>
            {
                var ways = await Cmd(c, t, "select provider, label from app.user_identities where user_id = app.current_user_id() order by created_at").RowsAsync();
                var account = await Cmd(c, t, """
                    select l.email, l.password_set_at as "setAt", l.totp_since as "factorSince", l.reset_by_server_at as "resetAt",
                           (select count(*) from app.recovery_codes r where r.user_id = l.user_id and r.used_at is null)::int as "codesLeft"
                    from app.local_accounts l where l.user_id = app.current_user_id()
                    """).RowAsync();
                var open = await Cmd(c, t, """
                    select id, method, device, created_at as "createdAt", last_used_at as "lastUsedAt", id = @me as current from app.sessions
                    where user_id = app.current_user_id() and last_used_at > now() - interval '8 hours' and created_at > now() - interval '30 days' order by id = @me desc, last_used_at desc
                    """).P("me", session.Id, NpgsqlDbType.Uuid).RowsAsync();
                string? Label(string? provider) => ways.FirstOrDefault(w => (string?)w["provider"] == provider)?["label"] as string;
                bool Has(string? provider) => ways.Any(w => (string?)w["provider"] == provider);
                var now = methods.Now;
                return Results.Ok(new
                {
                    methods = now.Where(m => m.Kind is OpenIdKind).Select(m => new { id = m.Scheme, kind = m.Kind.Id, name = m.Name, provider = m.Provider, connected = Has(m.Provider), label = Label(m.Provider), on = true, host = m.Host })
                        // Connected, but switched off on this server.
                        .Concat(ways.Where(w => (string)w["provider"]! != "local" && !now.Any(m => m.Provider == (string)w["provider"]!)).Select(w => new
                        {
                            id = "", kind = ((string)w["provider"]!).Split(':')[0], name = OffName((string)w["provider"]!), provider = (string?)w["provider"], connected = true, label = w["label"] as string, on = false, host = (string?)null,
                        })),
                    password = methods.Local is { } l ? new { name = l.Name, factor = l.Settings.GetValueOrDefault("secondFactor") is { Length: > 0 } f ? f : "optional" } : null,
                    account,
                    // Without an address that a provider has confirmed there is nothing to sign in with (local_add).
                    canAddPassword = account is null && await Cmd(c, t, "select email_verified from app.users where id = app.current_user_id()").ExecuteScalarAsync() is true,
                    sessions = open,
                    freshUntil = session.FreshUntil,
                });
            });
        });

        // ---------- showing that it is oneself ----------
        api.MapPost("/confirm", async (ConfirmBody b, HttpContext ctx, NpgsqlDataSource data, LocalSignIn signIn, Sessions sessions) =>
        {
            if (await sessions.CurrentAsync(ctx.User) is not { } session) return Results.Unauthorized();
            if (await signIn.ConfirmAsync(ctx, b.Password, b.Code) is { } problem) return problem;
            await SignInSql.ProveAsync(data, session.Id, ctx.User.UserId());
            return Results.NoContent();
        });
        api.MapPost("/confirm/{method}", (string method, HttpContext ctx, SignInMethods methods, Sessions sessions) => GoAsync("confirm", method, ctx, methods, sessions));

        api.MapPost("/sessions/end", async (EndSessionsBody b, HttpContext ctx, Db db, Sessions sessions) =>
        {
            await db.AsUserAsync(ctx.User.UserId(), async (c, t) => await Cmd(c, t, "select app.sessions_end_mine(@id, @k)").P("id", b.Id, NpgsqlDbType.Uuid).P("k", Sessions.HashOf(ctx.User), NpgsqlDbType.Bytea).ExecuteScalarAsync());
            sessions.Forget(ctx.User.UserId());
            return Results.NoContent();
        });
        api.MapPost("/reset-seen", async (HttpContext ctx, Db db) =>
        {
            await db.AsUserAsync(ctx.User.UserId(), async (c, t) => await Cmd(c, t, "select app.reset_seen()").ExecuteNonQueryAsync());
            return Results.NoContent();
        });

        // ---------- changes: only shortly after signing in or confirming ----------
        var change = api.MapGroup("").AddEndpointFilter(async (ctx, next) =>
        {
            var session = await ctx.HttpContext.RequestServices.GetRequiredService<Sessions>().CurrentAsync(ctx.HttpContext.User);
            return session is { } s && s.FreshUntil > DateTime.UtcNow ? await next(ctx) : Results.Text("Confirm your identity first.", statusCode: StatusCodes.Status403Forbidden);
        });

        // Starting again. Deleting everything asks for the same proof as changing the password.
        api.MapGet("/my-data", async (HttpContext ctx, Db db) => Results.Ok(await db.AsUserAsync(ctx.User.UserId(), async (c, t) =>
        {
            await using var cmd = new NpgsqlCommand("select * from app.my_data_counts()", c, t);
            await using var r = await cmd.ExecuteReaderAsync();
            await r.ReadAsync();
            return Enumerable.Range(0, r.FieldCount).ToDictionary(r.GetName, r.GetInt64);
        })));
        change.MapPost("/reset-data", async (ResetDataBody b, HttpContext ctx, Db db, PluginClient plugins) =>
        {
            if (b.Confirm != "RESET") return Results.BadRequest("Type RESET to confirm");
            List<(Ctrack.Plugins.Plugin, PluginSeat)> taken = [];
            List<string> commands = [];
            await db.AsUserAsync(ctx.User.UserId(), async (c, t) =>
            {
                commands = await PluginEndpoints.OnComputersAsync(c, t);
                taken = await PluginEndpoints.TakeAsync(c, t, ctx.User.UserId());
                await using var cmd = new NpgsqlCommand("select app.reset_my_data()", c, t) { CommandTimeout = 120 };
                await cmd.ExecuteNonQueryAsync();
                await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "user.reset", ctx.User.UserId().ToString());
                return true;
            });
            return Results.Ok(new { say = await PluginEndpoints.EndAsync(plugins, taken, b.Language is "sl" ? "sl" : "en"), commands });
        });

        // The account itself. What stands in the way is said before anything happens.
        api.MapGet("/to-pass-on", async (HttpContext ctx, Db db) => Results.Ok(await db.AsUserAsync(ctx.User.UserId(), (c, t) =>
            Cmd(c, t, "select id, name from app.communities_to_pass_on()").RowsAsync())));
        change.MapPost("/delete-account", async (DeleteAccountBody b, HttpContext ctx, Db db, PluginClient plugins) =>
        {
            if (b.Confirm != "DELETE") return Results.BadRequest("Type DELETE to confirm");
            var me = ctx.User.UserId();
            List<(Ctrack.Plugins.Plugin, PluginSeat)> taken = [];
            List<string> commands = [];
            try
            {
                await db.AsUserAsync(me, async (c, t) =>
                {
                    commands = await PluginEndpoints.OnComputersAsync(c, t);
                    taken = await PluginEndpoints.TakeAsync(c, t, me);
                    await Audit.WriteAsync(c, t, "user", me.ToString(), "user.delete", me.ToString());
                    await using var cmd = new NpgsqlCommand("select app.delete_my_account()", c, t) { CommandTimeout = 120 };
                    await cmd.ExecuteNonQueryAsync();
                    return true;
                });
            }
            catch (PostgresException e) when (e.SqlState == "P0001") { return Results.Conflict("You own communities that have other members. Transfer or delete these communities first."); }
            var say = await PluginEndpoints.EndAsync(plugins, taken, b.Language is "sl" ? "sl" : "en");
            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Ok(new { say, commands });
        });

        change.MapPost("/connect/{method}", (string method, HttpContext ctx, SignInMethods methods, Sessions sessions) => GoAsync("connect", method, ctx, methods, sessions));

        change.MapPost("/disconnect", async (DisconnectBody b, HttpContext ctx, NpgsqlDataSource data, SignInMethods methods, Sessions sessions) =>
        {
            var result = await SignInSql.DisconnectAsync(data, ctx.User.UserId(), b.Provider ?? "", methods.Providers, Sessions.HashOf(ctx.User)!);
            sessions.Forget(ctx.User.UserId());
            return result switch { "ok" => Results.NoContent(), "last" => Results.BadRequest("This is your only sign-in method. Add another one before removing it."), _ => Results.NotFound() };
        });

        change.MapPost("/password", async (NewPasswordBody b, HttpContext ctx, NpgsqlDataSource data, SignInMethods methods, LocalSignIn signIn, Passwords passwords, Sessions sessions, Db db) =>
        {
            if (methods.Local is null) return Results.NotFound();
            var (user, keep) = (ctx.User.UserId(), Sessions.HashOf(ctx.User)!);
            var account = await SignInSql.LocalAsync(data, null, user);
            var (email, name) = account is not null ? (account.Email, account.Name) : await db.AsUserAsync(user, async (c, t) =>
            {
                var row = (await Cmd(c, t, "select email, display_name as name from app.users where id = app.current_user_id()").RowAsync())!;
                return ((string)row["email"]!, (string)row["name"]!);
            });
            if (PasswordRules.Problem(b.Password, name, email) is { } problem) return Results.BadRequest(problem);
            var hash = await passwords.HashAsync(b.Password!, ctx.RequestAborted);
            if (account is not null)
            {
                await SignInSql.SetPasswordAsync(data, user, hash, keep);
                sessions.Forget(user);
                return Results.Ok(new { codes = (string[]?)null });
            }
            var (codes, hashes) = signIn.Codes(user);
            try { await SignInSql.AddLocalAsync(data, user, hash, hashes, keep); }
            catch (PostgresException e) when (e.SqlState == PgErrors.InsufficientPrivilege)
            {
                return Results.BadRequest("Email addresses from this provider are not accepted as verified on this server, so you cannot sign in with it. The server administrator can create a password link for you.");
            }
            catch (PostgresException e) when (e.SqlState == PgErrors.UniqueViolation)
            {
                return Results.BadRequest("This email address is already used for password sign-in by another account.");
            }
            sessions.Forget(user);
            return Results.Ok(new { codes });
        });

        change.MapPost("/factor", async (HttpContext ctx, NpgsqlDataSource data, SignInMethods methods, LocalSignIn signIn) =>
        {
            if (methods.Local is not { } l || await SignInSql.LocalAsync(data, null, ctx.User.UserId()) is not { } a) return Results.NotFound();
            return l.Settings.GetValueOrDefault("secondFactor") == "off" ? Results.BadRequest("Second factors are not enabled on this server.") : await signIn.BeginFactorAsync(ctx, a);
        });
        change.MapPost("/factor/confirm", async (CodeBody b, HttpContext ctx, NpgsqlDataSource data, SignInMethods methods, LocalSignIn signIn, Sessions sessions) =>
        {
            if (methods.Local is null || await SignInSql.LocalAsync(data, null, ctx.User.UserId()) is not { } a) return Results.NotFound();
            var (codes, problem) = await signIn.ConfirmFactorAsync(ctx, a, b.Code, Sessions.HashOf(ctx.User));
            return codes is null ? problem! : Results.Ok(new { codes });
        });
        change.MapPost("/factor/off", async (HttpContext ctx, NpgsqlDataSource data, Sessions sessions) =>
        {
            await SignInSql.FactorOffAsync(data, ctx.User.UserId(), Sessions.HashOf(ctx.User)!);
            sessions.Forget(ctx.User.UserId());
            return Results.NoContent();
        });
        change.MapPost("/recovery-codes", async (HttpContext ctx, NpgsqlDataSource data, Db db, SignInMethods methods, LocalSignIn signIn) =>
        {
            if (methods.Local is null || await SignInSql.LocalAsync(data, null, ctx.User.UserId()) is null) return Results.NotFound();
            var codes = await signIn.NewCodesAsync(ctx.User.UserId());
            await db.AsUserAsync(ctx.User.UserId(), async (c, t) => { await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "sign_in.recovery_codes"); return 0; });
            return Results.Ok(new { codes });
        });
    }

    /// <summary>
    /// Off to a provider for a signed-in person. A request of the page itself (with the header no other site can send), never a link;
    /// the browser is sent on by the page. Who asked, and from which session, stands in the state.
    /// </summary>
    private static async Task<IResult> GoAsync(string intent, string method, HttpContext ctx, SignInMethods methods, Sessions sessions)
    {
        if (methods.Find(method) is not { Kind: OpenIdKind }) return Results.NotFound();
        if (await sessions.CurrentAsync(ctx.User) is not { } session) return Results.Unauthorized();
        var asked = new AuthenticationProperties(new Dictionary<string, string?>
        {
            [OpenIdSignIn.Intent] = intent, [OpenIdSignIn.IntentUser] = ctx.User.UserId().ToString(), [OpenIdSignIn.IntentSession] = session.Id.ToString(),
        }) { RedirectUri = "/profile" };
        if (await OpenIdSignIn.AskAsync(ctx, method, asked) is not { } url) return Results.Text("The provider is currently unavailable. Try again shortly.", statusCode: StatusCodes.Status502BadGateway);
        ctx.Response.Headers.Remove("Location");
        ctx.Response.StatusCode = StatusCodes.Status200OK;
        return Results.Ok(new { url });
    }

    private static string OffName(string provider) => provider.StartsWith("oidc:", StringComparison.Ordinal) && Uri.TryCreate(provider[5..], UriKind.Absolute, out var u) ? u.Host : SignInKind.Find(provider)?.Name ?? provider;

    /// <summary>The hash of a link's secret; null when it can't be one.</summary>
    internal static byte[]? Token(string? token) => token is { Length: 43 } && token.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_') ? PairingCode.Hash(token) : null;

    internal static IResult Wait(HttpContext ctx, int seconds)
    {
        ctx.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        return Results.Text($"Too many attempts. Try again in {(seconds < 90 ? $"{seconds} seconds" : $"{(seconds + 59) / 60} minutes")}. Other sign-in methods are not affected.", statusCode: StatusCodes.Status429TooManyRequests);
    }

    /// <summary>The steps of signing in with an address and a password.</summary>
    public sealed class LocalSignIn(NpgsqlDataSource data, SignInKeys keys, Passwords passwords, SignInTries tries, SignInMethods methods, Sessions sessions,
        IDataProtectionProvider protection, IConfiguration config)
    {
        public const string StartAgain = "The sign-in attempt has expired. Start again with your email address and password.";
        private const string StepCookie = "ctrack_step";
        private static readonly TimeSpan StepTime = TimeSpan.FromMinutes(10);
        private readonly ITimeLimitedDataProtector _step = protection.CreateProtector("ctrack.sign-in-step.v1").ToTimeLimitedDataProtector();

        public async Task<IResult> PasswordAsync(HttpContext ctx, string? typed, string? password, bool replace)
        {
            if (PasswordRules.Address(typed) is not { } email || string.IsNullOrEmpty(password) || password.Length > 4 * PasswordRules.Most) return Results.BadRequest(Wrong);
            var (wait, right, known) = await tries.BeginAsync(ctx, "password", email);
            if (wait > 0) return Wait(ctx, wait);
            var account = await SignInSql.LocalAsync(data, email);
            var (same, old) = await passwords.CheckAsync(account?.Hash, password, known, ctx.RequestAborted);
            if (!same || account is not { Active: true }) return Results.BadRequest(Wrong);
            await right();
            if (!replace && await Sessions.WhoAsync(ctx) is { } who && who.UserId() != account.UserId) return Results.Text(SomebodyElse, statusCode: StatusCodes.Status409Conflict);
            if (old) await SignInSql.RehashAsync(data, account.UserId, account.Hash, await passwords.HashAsync(password, ctx.RequestAborted));
            return Results.Ok(new { next = await NextAsync(ctx, account) });
        }

        /// <summary>After the password: "code", "set-up" (required, and there is none yet), or signed in ("done").</summary>
        public async Task<string> NextAsync(HttpContext ctx, LocalAccount account)
        {
            // Who has a second factor needs it, whatever the console says now.
            var next = account.Factor is not null ? "code" : methods.Local?.Settings.GetValueOrDefault("secondFactor") == "required" ? "set-up" : "done";
            if (next == "done") await DoneAsync(ctx, account);
            else ctx.Response.Cookies.Append(StepCookie, _step.Protect(StepOf(account, next), StepTime),
                new CookieOptions { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/auth", MaxAge = StepTime, IsEssential = true });
            return next;
        }

        // Another password, or a factor set up meanwhile, makes a step that was begun before worthless.
        private static string StepOf(LocalAccount a, string next) => $"{a.UserId}|{next}|{a.PasswordSetAt.Ticks}";

        /// <summary>Who has given the right password in this browser and is at this step.</summary>
        public async Task<LocalAccount?> PendingAsync(HttpContext ctx, string next)
        {
            string step;
            try { step = _step.Unprotect(ctx.Request.Cookies[StepCookie] ?? ""); }
            catch (CryptographicException) { return null; }
            if (!Guid.TryParse(step.Split('|')[0], out var user) || await SignInSql.LocalAsync(data, null, user) is not { Active: true } a) return null;
            return step == StepOf(a, next) && (next == "code") == (a.Factor is not null) ? a : null;
        }

        public async Task DoneAsync(HttpContext ctx, LocalAccount account)
        {
            ctx.Response.Cookies.Delete(StepCookie, new CookieOptions { Path = "/auth", Secure = true });
            await sessions.StartAsync(ctx, account.UserId, methods.Local?.Name ?? "Password");
            tries.Remember(ctx, account.Email, account.UserId.ToString());
        }

        public async Task<IResult> CodeAsync(HttpContext ctx, string? code)
        {
            if (await PendingAsync(ctx, "code") is not { } account) return Results.BadRequest(StartAgain);
            var (wait, right, _) = await tries.BeginAsync(ctx, "code", account.UserId.ToString(), afterPassword: true);
            if (wait > 0) return Wait(ctx, wait);
            if (!await CodeRightAsync(account, code)) return Results.BadRequest(WrongCode);
            await right();
            await DoneAsync(ctx, account);
            return Results.Ok(new { next = "done" });
        }

        /// <summary>A code from the app or a recovery code; either is used up by it.</summary>
        private async Task<bool> CodeRightAsync(LocalAccount account, string? code)
        {
            if (OneTimeCode.Recovery(code) is { Length: > 0 } recovery) return await SignInSql.UseCodeAsync(data, account.UserId, keys.CodeHashes(account.UserId, recovery), spend: true);
            return OneTimeCode.Step(keys.OpenFactor(account.UserId, account.Factor!), OneTimeCode.Digits(code), DateTimeOffset.UtcNow) is { } step && await SignInSql.UseFactorAsync(data, account.UserId, step);
        }

        /// <summary>For somebody signed in: the password once more, and the code when there is a second factor. Null: all right.</summary>
        public async Task<IResult?> ConfirmAsync(HttpContext ctx, string? password, string? code)
        {
            if (methods.Local is null || await SignInSql.LocalAsync(data, null, ctx.User.UserId()) is not { Active: true } account) return Results.NotFound();
            if (string.IsNullOrEmpty(password) || password.Length > 4 * PasswordRules.Most) return Results.BadRequest("The password is incorrect.");
            var (wait, right, _) = await tries.BeginAsync(ctx, "password", account.Email);
            if (wait > 0) return Wait(ctx, wait);
            if (!(await passwords.CheckAsync(account.Hash, password, true, ctx.RequestAborted)).Right) return Results.BadRequest("The password is incorrect.");
            await right();
            if (account.Factor is null) return null;
            (wait, right, _) = await tries.BeginAsync(ctx, "code", account.UserId.ToString(), afterPassword: true);
            if (wait > 0) return Wait(ctx, wait);
            if (!await CodeRightAsync(account, code)) return Results.BadRequest(WrongCode);
            await right();
            return null;
        }

        /// <summary>A new secret for an authenticator app. It counts once a code from the app has shown that it is there.</summary>
        public async Task<IResult> BeginFactorAsync(HttpContext ctx, LocalAccount account)
        {
            var secret = OneTimeCode.NewSecret();
            if (!await SignInSql.BeginFactorAsync(data, account.UserId, keys.SealFactor(account.UserId, secret))) return Results.BadRequest("A second factor is already active. Turn it off first.");
            var site = config["Auth:Domain"] is { Length: > 0 } d ? d : ctx.Request.Host.Host;
            return Results.Ok(new { secret = OneTimeCode.ToBase32(secret), address = OneTimeCode.Address(secret, account.Email, site) });
        }

        /// <summary>The recovery codes that come with it, or what is wrong. All other sessions end.</summary>
        public async Task<(string[]? Codes, IResult? Problem)> ConfirmFactorAsync(HttpContext ctx, LocalAccount account, string? code, byte[]? keep)
        {
            if (account.PendingFactor is null || account.Factor is not null) return (null, Results.BadRequest("Restart the setup."));
            var (wait, right, _) = await tries.BeginAsync(ctx, "code", account.UserId.ToString(), afterPassword: true);
            if (wait > 0) return (null, Wait(ctx, wait));
            if (OneTimeCode.Step(keys.OpenFactor(account.UserId, account.PendingFactor), OneTimeCode.Digits(code), DateTimeOffset.UtcNow) is not { } step)
                return (null, Results.BadRequest("The code is incorrect. Check that the time on your phone is set automatically."));
            var (codes, hashes) = Codes(account.UserId);
            if (!await SignInSql.FactorOnAsync(data, account.UserId, account.PendingFactor, step, hashes, keep)) return (null, Results.BadRequest("Restart the setup."));
            sessions.Forget(account.UserId);
            await right();
            return (codes, null);
        }

        /// <summary>Ten codes to write down, and what is stored of them.</summary>
        public (string[] Codes, byte[][] Hashes) Codes(Guid user)
        {
            var codes = Enumerable.Range(0, OneTimeCode.RecoveryCodes).Select(_ => OneTimeCode.NewRecovery()).ToArray();
            return (codes, [.. codes.Select(c => keys.CodeHashes(user, OneTimeCode.Recovery(c))[0])]);
        }

        public async Task<string[]> NewCodesAsync(Guid user)
        {
            var (codes, hashes) = Codes(user);
            await SignInSql.NewCodesAsync(data, user, hashes);
            return codes;
        }
    }
}
