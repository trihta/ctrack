using System.Globalization;
using System.Security.Claims;
using Ctrack.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace Ctrack.Api;

/// <summary>
/// Google, Microsoft and every other provider with OpenID Connect: ASP.NET's own handler (code flow with PKCE, state, nonce and a cookie
/// that ties the answer to the browser that asked), with options made from the methods as they are now. Tokens never reach the
/// browser and are not stored.
/// Three things can be asked for: to sign in, to connect the provider to one's account, and to show again that it is oneself.
/// What was asked stands in the state, which only this server can write.
/// </summary>
public sealed class OpenIdSignIn(SignInMethods methods, ProviderClient client, ILogger<OpenIdSignIn> log) : IConfigureNamedOptions<OpenIdConnectOptions>
{
    public const string Intent = "ctrack.intent", IntentUser = "ctrack.user", IntentSession = "ctrack.session";
    private const string IssuerItem = "ctrack.issuer";
    private static readonly string[] Algorithms = ["RS256", "RS384", "RS512", "PS256", "PS384", "PS512", "ES256", "ES384", "ES512"];

    public static void Add(IServiceCollection services)
    {
        services.AddSingleton<SignInKeys>();
        services.AddSingleton<ProviderClient>();
        services.AddSingleton<SignInMethods>();
        services.AddHostedService(sp => sp.GetRequiredService<SignInMethods>());
        services.AddSingleton<IConfigureOptions<OpenIdConnectOptions>, OpenIdSignIn>();
        // What AddOpenIdConnect would register for one method known at the start.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<OpenIdConnectOptions>, OpenIdConnectPostConfigureOptions>());
        services.AddTransient<OpenIdConnectHandler>();
    }

    public static string Discovery(string authority) => authority.TrimEnd('/') + "/.well-known/openid-configuration";

    public void Configure(OpenIdConnectOptions o) { }

    public void Configure(string? name, OpenIdConnectOptions o)
    {
        if (methods.Find(name) is not { Kind: OpenIdKind kind } method) throw new InvalidOperationException("This sign-in method does not exist or is no longer available");
        o.Authority = kind.Authority(method.Settings);
        o.MetadataAddress = Discovery(o.Authority);
        o.ClientId = method.Settings["clientId"];
        o.ClientSecret = method.Secret;
        o.ResponseType = "code";
        o.UsePkce = true;
        // An address of its own for every provider: an answer from one can't pass as another's.
        o.CallbackPath = $"/auth/callback/{method.Scheme}";
        o.RemoteSignOutPath = o.SignedOutCallbackPath = default;
        o.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        o.SaveTokens = false;
        o.MapInboundClaims = false;
        o.GetClaimsFromUserInfoEndpoint = false;
        o.RequireHttpsMetadata = true;
        o.Scope.Clear();
        foreach (var scope in new[] { "openid", "profile", "email" }) o.Scope.Add(scope);
        if (client.For(kind) is { } http) o.Backchannel = http;
        o.TokenValidationParameters.ValidAlgorithms = Algorithms;
        // The issuer is checked here once more by the kind itself, against what the token says and not against what the provider's settings say.
        var settings = method.Settings;
        Func<string, bool>? right = kind switch
        {
            // One directory, perhaps given by its name: ASP.NET compares with the issuer Microsoft states for it.
            EntraKind when !EntraKind.Many.Contains(EntraKind.Tenant(settings)) => null,
            EntraKind => issuer => SignInPolicy.EntraIssuerAllowed(issuer, SignIn.Split(settings.GetValueOrDefault("tenants"))),
            GoogleKind => issuer => issuer is "https://accounts.google.com" or "accounts.google.com",
            _ => issuer => issuer == kind.Authority(settings),
        };
        if (right is not null)
            o.TokenValidationParameters.IssuerValidator = (issuer, _, _) => right(issuer) ? issuer : throw new SecurityTokenInvalidIssuerException(SignInPolicy.WrongDirectory);

        o.Events.OnRedirectToIdentityProvider = async ctx =>
        {
            if (ctx.Properties.Items.TryGetValue(Intent, out var intent) && intent is not null) ctx.ProtocolMessage.Prompt = kind.AskAgain;
            // The answer comes as a form, so that the code stands in no address. Where a provider can't do that, as part of the address.
            var provider = await ctx.Options.ConfigurationManager!.GetConfigurationAsync(ctx.HttpContext.RequestAborted);
            if (provider.ResponseModesSupported is { Count: > 0 } modes && !modes.Contains(OpenIdConnectResponseMode.FormPost)) ctx.ProtocolMessage.ResponseMode = null;
        };
        o.Events.OnMessageReceived = async ctx =>
        {
            // Only a code, which the server itself changes into a token with its secret. ASP.NET would also take a token that comes with the
            // answer: any token for this client, from anywhere, and Google and Microsoft call a person the same for every client.
            var m = ctx.ProtocolMessage;
            if (m.IdToken is not null || m.AccessToken is not null || m.GetParameter("token") is not null || string.IsNullOrEmpty(m.Code) && string.IsNullOrEmpty(m.Error))
            {
                ctx.Fail("Not the answer that was asked for");
                return;
            }
            // RFC 9207: a provider that says who answers must be the one that was asked.
            if (ctx.ProtocolMessage.GetParameter("iss") is { Length: > 0 } iss && kind is not EntraKind
                && iss != (await ctx.Options.ConfigurationManager!.GetConfigurationAsync(ctx.HttpContext.RequestAborted)).Issuer) ctx.Fail("Another provider has answered");
        };
        o.Events.OnTokenValidated = ctx =>
        {
            // Who it is comes from the token endpoint's answer and from nowhere else.
            if (ctx.TokenEndpointResponse?.IdToken is null || ctx.ProtocolMessage?.IdToken is not null) { ctx.Fail("Not from the token endpoint"); return Task.CompletedTask; }
            ctx.Properties!.Items[IssuerItem] = ctx.SecurityToken.Issuer; // ASP.NET takes it out of the claims
            return Task.CompletedTask;
        };
        // After everything has been checked, the nonce too.
        o.Events.OnTicketReceived = ctx => FinishAsync(ctx, method, kind);
        o.Events.OnRemoteFailure = ctx =>
        {
            Refuse(ctx.HttpContext, method.Scheme, SignInPolicy.FailureReason(ctx.Failure), ctx.Properties);
            ctx.HandleResponse();
            return Task.CompletedTask;
        };
    }

    /// <summary>Back to the page the person came from, with one word for why.</summary>
    private void Refuse(HttpContext http, string scheme, string reason, AuthenticationProperties? asked)
    {
        log.LogWarning("Sign-in with {Method} refused: {Reason}", scheme, reason);
        http.Response.Redirect(asked?.Items.ContainsKey(Intent) == true ? $"/profile?signin={reason}" : $"/?signin_error={reason}");
    }

    private async Task FinishAsync(TicketReceivedContext ctx, SignInMethod method, OpenIdKind kind)
    {
        ctx.HandleResponse(); // the cookie is made here, not by the handler
        var (http, p, asked) = (ctx.HttpContext, ctx.Principal!, ctx.Properties!);
        void No(string reason) => Refuse(http, method.Scheme, reason, asked);

        // Switched off while the person was at the provider.
        if (http.RequestServices.GetRequiredService<SignInMethods>().Find(method.Scheme)?.SameAs(method) != true) { No("failed"); return; }
        if (kind.Person(method.Settings, asked.Items[IssuerItem] ?? "", c => p.FindFirst(c)?.Value) is not var (provider, subject)) { No("directory"); return; }
        if (subject.Length > 500) { No("failed"); return; }

        var email = p.FindFirst("email")?.Value ?? p.FindFirst("preferred_username")?.Value ?? "";
        if (email.Length > 320) email = "";
        var name = p.FindFirst("name")?.Value ?? "";
        if (name.Length > 300) name = name[..300]; // as much as the database takes
        var config = http.RequestServices.GetRequiredService<IConfiguration>();
        var trusted = email.Contains('@') && SignInPolicy.EmailVerified(kind.Id, p.FindFirst("email_verified")?.Value, p.FindFirst("tid")?.Value, config);

        var data = http.RequestServices.GetRequiredService<NpgsqlDataSource>();
        var sessions = http.RequestServices.GetRequiredService<Sessions>();
        var client = method.Settings["clientId"];
        var found = await SignInSql.FindAsync(data, provider, subject, client);
        // Known, but from another client: until the server's owner has approved this one, it may be somebody else's (docs/auth.md).
        if (found is { ClientOk: false }) { No("client"); return; }
        var known = found?.User;

        if (asked.Items.TryGetValue(Intent, out var intent) && intent is not null)
        {
            // Asked for by a signed-in person with a request of their own page, and answered in the same browser (the handler's cookie).
            var user = Guid.Parse(asked.Items[IntentUser]!);
            var session = Guid.Parse(asked.Items[IntentSession]!);
            if (p.FindFirst("auth_time")?.Value is { } time && long.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out var at)
                && DateTimeOffset.FromUnixTimeSeconds(Math.Min(at, 253402300799)) < DateTimeOffset.UtcNow.AddMinutes(-10)) { No("old"); return; }
            var result = intent == "connect" ? await SignInSql.ConnectAsync(data, user, session, provider, subject, email, trusted, client)
                : known != user ? "other_person" : await SignInSql.ProveAsync(data, session, user) ? "confirmed" : "session";
            if (result == "ok") { sessions.Forget(user); result = "connected"; }
            http.Response.Redirect($"/profile?signin={result}");
            return;
        }

        if (known is null && SignInPolicy.RegistrationRefusal(kind.Id, trusted, email, methods.Registration) is { } refusal) { No(refusal); return; }
        try
        {
            var uid = await SignInSql.ResolveAsync(data, provider, subject, email, name, trusted);
            await SignInSql.CameAsync(data, provider, subject, client);
            await sessions.StartAsync(http, uid, method.Name, name);
        }
        catch (PostgresException e) when (e.SqlState == PgErrors.InvalidAuthorization) { No("disabled"); return; }
        http.Response.Redirect(SignIn.LocalAddress(ctx.ReturnUri));
    }

    /// <summary>Sends the browser to the provider. Null: it can't be reached.</summary>
    public static async Task<string?> AskAsync(HttpContext ctx, string scheme, AuthenticationProperties properties)
    {
        try { await ctx.ChallengeAsync(scheme, properties); }
        // Its settings could not be fetched: not there, not https, or in a network this server doesn't go to.
        catch (Exception e) when (e is InvalidOperationException or IOException or HttpRequestException && !ctx.Response.HasStarted)
        {
            ctx.RequestServices.GetRequiredService<ILogger<OpenIdSignIn>>().LogWarning("The provider of {Method} cannot be reached ({Kind})", scheme, e.GetType().Name);
            return null;
        }
        // The provider's settings say where to go. The page follows this address, so nothing but https: never javascript: or a program on the device.
        if (Uri.TryCreate(ctx.Response.Headers.Location.ToString(), UriKind.Absolute, out var address) && address.Scheme == "https") return address.AbsoluteUri;
        ctx.Response.Headers.Remove("Location");
        ctx.Response.StatusCode = StatusCodes.Status200OK;
        return null;
    }
}
