namespace Ctrack.Api;

/// <summary>
/// Cookie-authenticated APIs need CSRF protection. State-changing requests to /api, and to /auth (so that nobody is signed in to somebody
/// else's account without noticing), must carry
/// a custom header, which a browser will not send cross-site without a CORS preflight (and we allow no CORS).
/// The answers of sign-in providers (/auth/callback/...) come before this, in the handler that checks where they are from.
/// </summary>
public sealed class CsrfHeaderMiddleware(RequestDelegate next)
{
    public const string HeaderName = "X-Ctrack-Csrf";

    public Task InvokeAsync(HttpContext ctx)
    {
        var method = ctx.Request.Method;
        var safe = HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);
        if (!safe && (ctx.Request.Path.StartsWithSegments("/api") || ctx.Request.Path.StartsWithSegments("/auth")) && !ctx.Request.Headers.ContainsKey(HeaderName))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return ctx.Response.WriteAsync($"Missing {HeaderName} header");
        }
        return next(ctx);
    }
}
