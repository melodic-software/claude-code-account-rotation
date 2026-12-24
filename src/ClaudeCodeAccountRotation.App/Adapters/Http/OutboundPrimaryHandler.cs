using System.Diagnostics.CodeAnalysis;
using System.Net.Http;

namespace ClaudeCodeAccountRotation.App.Adapters.Http;

internal static class OutboundPrimaryHandler
{
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The HTTP client factory owns the handler and disposes it when the handler lifetime ends.")]
    public static SocketsHttpHandler Create() => new()
    {
        // A 307 or 308 would send the request body again, and the token request's body is the refresh token:
        // https://www.rfc-editor.org/rfc/rfc9110.html#section-15.4.8
        AllowAutoRedirect = false,
        // A handler set by hand loses the factory's two-minute connection lifetime, which keeps a held client on current DNS:
        // https://learn.microsoft.com/en-us/dotnet/core/extensions/httpclient-factory#httpclient-lifetime-management
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    };
}
