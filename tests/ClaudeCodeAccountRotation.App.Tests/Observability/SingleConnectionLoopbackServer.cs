using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace ClaudeCodeAccountRotation.App.Tests.Observability;

internal static class SingleConnectionLoopbackServer
{
    private static readonly SocketsHttpHandler _oneConnectionPerServer = new() { MaxConnectionsPerServer = 1, UseProxy = false };

    public static void ListenOnLoopback(this WebApplicationBuilder builder) =>
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");

    public static HttpClient CreateSingleConnectionClient(this WebApplication app) =>
        new(_oneConnectionPerServer, disposeHandler: false) { BaseAddress = new Uri(app.Urls.Single()) };
}
