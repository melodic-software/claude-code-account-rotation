using Microsoft.AspNetCore.Http;

namespace ClaudeCodeAccountRotation.App.Security;

internal sealed class SecurityHeadersMiddleware(RequestDelegate next)
{
    internal const string ContentSecurityPolicy = "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'";

    internal const string ContentTypeOptions = "nosniff";

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Response.Headers.ContentSecurityPolicy = ContentSecurityPolicy;
        context.Response.Headers.XContentTypeOptions = ContentTypeOptions;
        return next(context);
    }
}
