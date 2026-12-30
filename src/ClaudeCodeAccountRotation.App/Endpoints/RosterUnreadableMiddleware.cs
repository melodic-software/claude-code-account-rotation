using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using Microsoft.AspNetCore.Http;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal sealed class RosterUnreadableMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            await next(context);
        }
        catch (RosterUnreadableException exception) when (!context.Response.HasStarted)
        {
            await EndpointRefusals.Refused("RosterUnreadable", exception.Message).ExecuteAsync(context);
        }
    }
}
