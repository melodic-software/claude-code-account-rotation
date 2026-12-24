using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static class OldCredentialEndpoints
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        routes.MapGet("/api/old-credentials", static (OldCredentialFiles files) => Results.Ok(files.List()));

        RouteGroupBuilder mutations = routes.MapGroup("/api").AddEndpointFilter<SameOriginMutationFilter>();
        mutations.MapPost("/old-credentials/delete", DeleteAsync);
    }

    private static async Task<IResult> DeleteAsync(
        JsonObject body,
        OldCredentialFiles files,
        AppEventBus eventBus,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (body["confirm"] is not JsonValue confirm || !confirm.TryGetValue(out bool confirmed) || !confirmed)
        {
            return EndpointRefusals.Refused("NotConfirmed", "Nothing was deleted: the request did not confirm the deletion.");
        }

        List<string> names = body["paths"] is JsonArray paths
            ? [.. paths.Select(static path => path is JsonValue value && value.TryGetValue(out string? name) ? name : string.Empty)]
            : [];
        if (names.Count == 0)
        {
            return EndpointRefusals.Refused("NothingNamed", "Nothing was deleted: the request named no file.");
        }

        Result<OldCredentialDeletion, string> deletion = await files.DeleteAsync(names, cancellationToken);
        if (deletion.IsSuccess)
        {
            if (deletion.Value.Deleted.Count > 0)
            {
                _ = eventBus.Publish(AppEventTypes.CredentialsChanged, new JsonObject
                {
                    ["deletedCount"] = deletion.Value.Deleted.Count,
                });
            }

            return Results.Ok(deletion.Value);
        }

        return deletion.Error == OldCredentialFiles.SwitchInFlight
            ? EndpointRefusals.Refused(deletion.Error, "Nothing was deleted: a switch or hand-off is still open; let it finish, then try again.")
            : EndpointRefusals.Refused(deletion.Error, "Another credential change is in progress; try again in a moment.");
    }
}
