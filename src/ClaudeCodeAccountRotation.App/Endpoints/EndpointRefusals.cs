using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Http;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static class EndpointRefusals
{
    public static IResult Refused(string refusal, string message) =>
        Results.Json(new SwitchRefusalView(refusal, message), statusCode: StatusCodes.Status409Conflict);

    public static IResult Refused(SwitchRefusal refusal, IReadOnlyList<string>? activeHolders = null) =>
        Results.Json(SwitchRefusalView.Of(refusal, activeHolders), statusCode: StatusCodes.Status409Conflict);

    public static bool NeedsCredentials(SwitchRefusal refusal) =>
        refusal is SwitchRefusal.TargetHasNoCredentials or SwitchRefusal.NoFreeSessionFamily or SwitchRefusal.HeldByOtherSide;

    public static IResult ErrorConflict(string error) =>
        Results.Json(new { error }, statusCode: StatusCodes.Status409Conflict);

    public static IResult MutationInProgress() =>
        Refused("MutationInProgress", "Another credential change is in progress; try again in a moment.");

    public static IResult NotOnRoster(AccountEmail email) =>
        Results.NotFound(new { error = email.Value + " is not on the roster." });

    public static IResult NotOnRosterForBrowser(AccountEmail email) =>
        Refused("NotOnRoster", email.Value + " is not on the roster; add it first so its browser mapping is known.");
}
