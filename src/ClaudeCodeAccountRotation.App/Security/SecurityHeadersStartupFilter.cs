using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace ClaudeCodeAccountRotation.App.Security;

internal sealed class SecurityHeadersStartupFilter : IStartupFilter
{
    // Startup filters run in registration order, and CreateBuilder has already registered ASP.NET's host filter:
    // https://learn.microsoft.com/aspnet/core/fundamentals/startup#extend-startup-with-startup-filters
    public static void AddFirst(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.Insert(0, ServiceDescriptor.Singleton<IStartupFilter, SecurityHeadersStartupFilter>());
    }

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        ArgumentNullException.ThrowIfNull(next);
        return app =>
        {
            app.UseMiddleware<SecurityHeadersMiddleware>();
            next(app);
        };
    }
}
