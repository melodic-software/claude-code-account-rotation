using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ClaudeCodeAccountRotation.App.Endpoints;

/// <summary>
/// On-demand trigger seam for opt-in CI Console API key auto-rotation:
/// <c>POST /api/key-credit/check</c> runs one pass of
/// <see cref="ApiKeyAutoRotationCoordinator"/> immediately.
/// </summary>
internal static class KeyCreditEndpoints
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder mutations = routes.MapGroup("/api").AddEndpointFilter<SameOriginMutationFilter>();

        mutations.MapPost("/key-credit/check", static async (
            ApiKeyAutoRotationCoordinator coordinator,
            CancellationToken cancellationToken) =>
        {
            ArgumentNullException.ThrowIfNull(coordinator);
            if (!coordinator.IsEnabled)
            {
                return Results.Json(
                    new SwitchRefusalView("AutoRotationDisabled", "API key auto-rotation is disabled in config.json (apiKeyAutoRotation.enabled)."),
                    statusCode: StatusCodes.Status409Conflict);
            }

            ApiKeyAutoRotationPassResult result = await coordinator.RunPassAsync(cancellationToken);
            if (result.Skipped)
            {
                return Results.Json(
                    new SwitchRefusalView("CheckInProgress", result.Summary),
                    statusCode: StatusCodes.Status409Conflict);
            }

            return Results.Ok(result);
        });
    }
}
