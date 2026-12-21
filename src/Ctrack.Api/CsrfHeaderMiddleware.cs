namespace Ctrack.Api;

/// <summary>
/// Cookie-authenticated APIs need CSRF protection. State-changing /api requests must carry
/// a custom header, which a browser will not send cross-site without a CORS preflight (and we allow no CORS).
/// </summary>
public sealed class CsrfHeaderMiddleware(RequestDelegate next)
{
    public const string HeaderName = "X-Ctrack-Csrf";

    public Task InvokeAsync(HttpContext ctx)
    {
        var method = ctx.Request.Method;
        var safe = HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);
        if (!safe && ctx.Request.Path.StartsWithSegments("/api") && !ctx.Request.Headers.ContainsKey(HeaderName))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return ctx.Response.WriteAsync($"Missing {HeaderName} header");
        }
        return next(ctx);
    }
}
