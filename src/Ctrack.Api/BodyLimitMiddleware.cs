using Microsoft.AspNetCore.Http.Metadata;

namespace Ctrack.Api;

/// <summary>How large a request to this address may be; null: the endpoint sets the limit itself before it reads.</summary>
public sealed record BodyLimit(long? MaxRequestBodySize) : IRequestSizeLimitMetadata
{
    /// <summary>Everything without a limit of its own. Far more than any form sends.</summary>
    public const long Default = 1 << 20;
}

/// <summary>
/// Refuses a request that says it is too large before anything of it is read. The web server stops one that doesn't say so, or lies: it
/// has the default as its own limit, and routing gives it the endpoint's.
/// </summary>
public sealed class BodyLimitMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext ctx)
    {
        var own = ctx.GetEndpoint()?.Metadata.GetMetadata<IRequestSizeLimitMetadata>();
        var limit = own is null ? BodyLimit.Default : own.MaxRequestBodySize;
        if (limit is null || ctx.Request.ContentLength is not { } length || length <= limit) return next(ctx);
        ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        return Task.CompletedTask;
    }
}
