using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static class DashboardEndpoints
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        routes.MapGet("/api/dashboard", static async (
            DashboardAssembler assembler,
            WslSwitch coordinator,
            DashboardState state,
            CancellationToken cancellationToken) =>
        {
            if (await coordinator.ReconcileAsync(cancellationToken) is { Decided: true } pass)
            {
                state.Publish(current => current with { HandOffBanner = pass.Banner });
            }

            return Results.Ok(await assembler.AssembleAsync(cancellationToken));
        });

        routes.MapGet("/api/browser-profiles", static async (IBrowserProfileReader profiles, CancellationToken cancellationToken) =>
            Results.Ok((await profiles.ReadAsync(cancellationToken)).Select(View).ToList()));
    }

    private static BrowserProfileView View(BrowserProfile profile) => new(
        profile.Browser.ToString().ToLowerInvariant(),
        profile.Directory,
        profile.Name,
        profile.SignedInAs?.Value);
}
