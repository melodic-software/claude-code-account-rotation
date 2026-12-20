using System.Net;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using Microsoft.AspNetCore.Http;

namespace ClaudeCodeAccountRotation.App.Security;

/// <summary>
/// Keeps the dashboard and control routes strictly loopback-only while allowing
/// signed <c>/api/peer/v2/*</c> traffic on loopback or the configured
/// <c>machine.meshListenAddress</c> host.
/// </summary>
internal sealed class LoopbackHostMiddleware(RequestDelegate next)
{
    private static readonly string[] _loopbackHosts = ["localhost", "127.0.0.1", "[::1]", "::1"];

    public Task InvokeAsync(HttpContext context, ClaudeCodeAccountRotationConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!IsAllowedRequest(context, configuration))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return context.Response.WriteAsJsonAsync(new { error = "this page answers loopback requests only" }, context.RequestAborted);
        }

        return next(context);
    }

    private static bool IsAllowedRequest(HttpContext context, ClaudeCodeAccountRotationConfiguration configuration)
    {
        string host = context.Request.Host.Host;
        MeshListenEndpoint? meshEndpoint = ParseMeshEndpoint(configuration);
        bool isLoopbackHost = IsLoopbackHost(host);
        bool arrivedOnMeshListener = ArrivedOnMeshOnlyListener(context, configuration, meshEndpoint);

        if (context.Request.Path.StartsWithSegments("/api/peer/v2", StringComparison.Ordinal))
        {
            if (meshEndpoint is not null && meshEndpoint.MatchesHost(host))
            {
                return true;
            }

            return !arrivedOnMeshListener && isLoopbackHost;
        }

        return !arrivedOnMeshListener && isLoopbackHost;
    }

    private static MeshListenEndpoint? ParseMeshEndpoint(ClaudeCodeAccountRotationConfiguration configuration)
    {
        if (configuration.Machine?.MeshListenAddress is not string listen)
        {
            return null;
        }

        Result<MeshListenEndpoint, string> parsed = MeshListenEndpoint.Parse(listen);
        return parsed.IsSuccess ? parsed.Value : null;
    }

    private static bool IsLoopbackHost(string host) =>
        _loopbackHosts.Contains(host, StringComparer.OrdinalIgnoreCase);

    private static bool ArrivedOnMeshOnlyListener(
        HttpContext context,
        ClaudeCodeAccountRotationConfiguration configuration,
        MeshListenEndpoint? meshEndpoint)
    {
        if (context.Connection.LocalIpAddress is IPAddress localIp && !IPAddress.IsLoopback(localIp))
        {
            return true;
        }

        return meshEndpoint is not null
            && context.Connection.LocalPort > 0
            && configuration.ListenPort > 0
            && context.Connection.LocalPort == meshEndpoint.Port
            && context.Connection.LocalPort != configuration.ListenPort;
    }
}
