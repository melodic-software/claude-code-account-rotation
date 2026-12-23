using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Http;

namespace ClaudeCodeAccountRotation.App.Endpoints;

/// <summary>The refusals more than one route answers with, worded once.</summary>
internal static class EndpointRefusals
{
    /// <summary>A 409 naming the refusal and saying why, which the page shows as it is.</summary>
    public static IResult Refused(string refusal, string message) =>
        Results.Json(new SwitchRefusalView(refusal, message), statusCode: StatusCodes.Status409Conflict);

    /// <summary>A 409 for a switch refusal, in the sentence every route gives it.</summary>
    public static IResult Refused(SwitchRefusal refusal, IReadOnlyList<string>? activeHolders = null) =>
        Results.Json(SwitchRefusalView.Of(refusal, activeHolders), statusCode: StatusCodes.Status409Conflict);

    /// <summary>A 409 when active Claude Code sessions are running and the caller did not pass <c>force=true</c>.</summary>
    public static IResult RefusedActiveSessions(IReadOnlyList<ActiveClaudeSession> sessions) =>
        Results.Json(SwitchRefusalView.OfActiveSessions(sessions), statusCode: StatusCodes.Status409Conflict);

    /// <summary>A 409 whose body is one <c>error</c> sentence.</summary>
    public static IResult ErrorConflict(string error) =>
        Results.Json(new { error }, statusCode: StatusCodes.Status409Conflict);

    /// <summary>A 409 for a route that could not take the credential mutation gate in time.</summary>
    public static IResult MutationInProgress() =>
        Refused("MutationInProgress", "Another credential change is in progress; try again in a moment.");

    public static IResult NotOnRoster(AccountEmail email) =>
        Results.NotFound(new { error = email.Value + " is not on the roster." });

    /// <summary>A route that opens the account's mapped browser profile, for an account the roster does not name.</summary>
    public static IResult NotOnRosterForBrowser(AccountEmail email) =>
        Refused("NotOnRoster", email.Value + " is not on the roster; add it first so its browser mapping is known.");
}
