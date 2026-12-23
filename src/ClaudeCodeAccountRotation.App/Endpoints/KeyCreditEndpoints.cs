using ClaudeCodeAccountRotation.App.Accounts;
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
                return EndpointRefusals.Refused("AutoRotationDisabled", "API key auto-rotation is disabled in config.json (apiKeyAutoRotation.enabled).");
            }

            ApiKeyAutoRotationPassResult result = await coordinator.RunPassAsync(cancellationToken);
            if (result.Skipped)
            {
                return EndpointRefusals.Refused("CheckInProgress", result.Summary);
            }

            return Results.Ok(result);
        });
    }
}
