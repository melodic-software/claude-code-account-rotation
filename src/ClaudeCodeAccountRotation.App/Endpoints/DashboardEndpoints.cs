using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Fleet.Edge;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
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
            [AsParameters] DashboardServices services,
            CancellationToken cancellationToken) =>
        {
            if (services.Configuration.Machine?.Role == MachineRole.Edge)
            {
                return Results.Ok(await services.Edge.GetDashboardAsync(cancellationToken));
            }

            return Results.Ok(await AssembleAsync(services.Assembler, services.Coordinator, services.State, cancellationToken));
        });

        routes.MapGet("/api/browser-profiles", static async (IBrowserProfileReader profiles, CancellationToken cancellationToken) =>
            Results.Ok((await profiles.ReadAsync(cancellationToken)).Select(View).ToList()));
    }

    internal static async Task<DashboardView> AssembleAsync(
        DashboardAssembler assembler,
        WslSwitch coordinator,
        DashboardState state,
        CancellationToken cancellationToken)
    {
        if (await coordinator.ReconcileAsync(cancellationToken) is { Decided: true } pass)
        {
            state.Publish(current => current with { HandOffBanner = pass.Banner });
        }

        return await assembler.AssembleAsync(cancellationToken);
    }

    private static BrowserProfileView View(BrowserProfile profile) => new(
        profile.Browser.ToString().ToLowerInvariant(),
        profile.Directory,
        profile.Name,
        profile.SignedInAs?.Value);

    private sealed record DashboardServices(
        DashboardAssembler Assembler,
        WslSwitch Coordinator,
        DashboardState State,
        ClaudeCodeAccountRotationConfiguration Configuration,
        FleetEdgeProxyService Edge);
}
