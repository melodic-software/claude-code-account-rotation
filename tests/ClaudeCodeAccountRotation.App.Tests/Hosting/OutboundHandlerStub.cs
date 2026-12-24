using System.Net.Http;
using ClaudeCodeAccountRotation.App.Adapters.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace ClaudeCodeAccountRotation.App.Tests.Hosting;

internal static class OutboundHandlerStub
{
    public static void Install(IServiceCollection services, HttpMessageHandler handler)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(handler);
        Replace(services, nameof(AnthropicUsageEndpointClient), handler);
        Replace(services, nameof(ClaudeOAuthTokenRefreshClient), handler);
        Replace(services, nameof(AnthropicAdminKeysClient), handler);
    }

    private static void Replace(IServiceCollection services, string name, HttpMessageHandler handler) =>
        services.Configure<HttpClientFactoryOptions>(name, options =>
            options.HttpMessageHandlerBuilderActions.Add(builder =>
            {
                HttpMessageHandler previous = builder.PrimaryHandler;
                if (!ReferenceEquals(previous, handler))
                {
                    previous.Dispose();
                }

                builder.PrimaryHandler = handler;
            }));
}
