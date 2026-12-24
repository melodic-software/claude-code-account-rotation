using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace ClaudeCodeAccountRotation.App.Security;

internal sealed class SameOriginMutationFilter : IEndpointFilter
{
    public const string HeaderName = "X-Claude-Code-Account-Rotation";

    private readonly LoopbackOrigins _origins;

    public SameOriginMutationFilter(LoopbackOrigins origins)
    {
        ArgumentNullException.ThrowIfNull(origins);
        _origins = origins;
    }

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        HttpRequest request = context.HttpContext.Request;

        if (!request.Headers.ContainsKey(HeaderName))
        {
            return Results.Json(new { error = "mutations require the " + HeaderName + " header" }, statusCode: StatusCodes.Status403Forbidden);
        }

        if (request.Headers.TryGetValue("Origin", out StringValues origin)
            && origin.Count > 0
            && !_origins.Allows(origin.ToString()))
        {
            return Results.Json(new { error = "cross-origin mutations are refused" }, statusCode: StatusCodes.Status403Forbidden);
        }

        return await next(context);
    }
}

internal sealed class LoopbackOrigins
{
    private string[] _ownOrigins;

    public LoopbackOrigins(int port)
    {
        _ownOrigins = ForPort(port);
    }

    public void UseBoundPort(int port) => Volatile.Write(ref _ownOrigins, ForPort(port));

    public bool Allows(string origin) =>
        Volatile.Read(ref _ownOrigins).Contains(origin, StringComparer.OrdinalIgnoreCase);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S5332:Using clear-text protocols is security-sensitive", Justification = "These are this app's own loopback origins, compared against the Origin header; Kestrel listens on plain HTTP on loopback only, so no request is sent in clear text over a network.")]
    private static string[] ForPort(int port)
    {
        string suffix = ":" + port.ToString(CultureInfo.InvariantCulture);
        return ["http://localhost" + suffix, "http://127.0.0.1" + suffix, "http://[::1]" + suffix];
    }
}
