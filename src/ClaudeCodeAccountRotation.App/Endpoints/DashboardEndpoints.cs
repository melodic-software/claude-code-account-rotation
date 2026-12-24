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
            [AsParameters] DashboardServices services,
            CancellationToken cancellationToken) =>
                Results.Ok(await AssembleAsync(services.Assembler, services.Reconciler, cancellationToken)));

        routes.MapGet("/api/browser-profiles", static async (IBrowserProfileReader profiles, CancellationToken cancellationToken) =>
            Results.Ok((await profiles.ReadAsync(cancellationToken)).Select(View).ToList()));
    }

    internal static Task<DashboardView> AssembleAsync(
        DashboardAssembler assembler,
        WslReconciliationScheduler reconciler,
        CancellationToken cancellationToken)
    {
        reconciler.Trigger();
        return assembler.AssembleAsync(cancellationToken);
    }

    private static BrowserProfileView View(BrowserProfile profile) => new(
        profile.Browser.ToString().ToLowerInvariant(),
        profile.Directory,
        profile.Name,
        profile.SignedInAs?.Value);

    private sealed record DashboardServices(
        DashboardAssembler Assembler,
        WslReconciliationScheduler Reconciler);
}
