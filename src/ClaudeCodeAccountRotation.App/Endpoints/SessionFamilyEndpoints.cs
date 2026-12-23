using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ClaudeCodeAccountRotation.App.Endpoints;

/// <summary>
/// Endpoints for minting and removing secondary single-holder OAuth session
/// families on an account so the same account can run simultaneously across
/// Windows and WSL (or multiple targets) with zero copied tokens.
/// </summary>
internal static class SessionFamilyEndpoints
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder mutations = routes.MapGroup("/api").AddEndpointFilter<SameOriginMutationFilter>();

        mutations.MapPost("/accounts/{email}/sessions/login", static async (
            string email,
            RosterFile rosterFile,
            ISessionFamilyLoginRunner runner,
            IBrowserLauncher browsers,
            CancellationToken cancellationToken) =>
        {
            Result<AccountEmail, string> parsed = AccountEmail.Parse(email);
            if (parsed.IsFailure)
            {
                return Results.BadRequest(new { error = parsed.Error });
            }

            AccountEmail target = parsed.Value;
            RosterEntry? entry = (await rosterFile.ReadAsync(cancellationToken)).Find(target);
            if (entry is null)
            {
                return EndpointRefusals.NotOnRosterForBrowser(target);
            }

            Result<LoginSession, SessionFamilyLoginError> started = await runner.StartSessionFamilyAsync(target, familyId: null, cancellationToken);
            if (started.IsFailure)
            {
                string refusalCode = started.Error.Kind switch
                {
                    SessionFamilyLoginErrorKind.LoginInProgress => "LoginInProgress",
                    SessionFamilyLoginErrorKind.LimitReached => "SessionFamilyLimitReached",
                    _ => "LoginCouldNotStart",
                };
                return EndpointRefusals.Refused(refusalCode, started.Error.Message);
            }

            LoginSession session = started.Value;
            return Results.Ok(LoginEndpoints.View(session, LoginEndpoints.OpenSignIn(browsers, entry, session)));
        });

        mutations.MapDelete("/accounts/{email}/sessions/{familyId}", static async (
            string email,
            string familyId,
            bool? logout,
            ProfileFolderStore profiles,
            SessionFamilyStore sessionFamilies,
            ClaudeStateFile stateFile,
            ICredentialPairStore pairs,
            IClaudeCliLogout cli,
            RecoveryFiles recovery,
            SharedStoreSlots slots,
            ILoginSessionRunner logins,
            CredentialMutationGate gate,
            SwitchOptions options,
            LiveOwnerRecord liveOwner,
            CancellationToken cancellationToken) =>
        {
            Result<AccountEmail, string> parsedEmail = AccountEmail.Parse(email);
            if (parsedEmail.IsFailure)
            {
                return Results.BadRequest(new { error = parsedEmail.Error });
            }

            Result<SessionFamilyId, string> parsedFamily = SessionFamilyId.Parse(familyId);
            if (parsedFamily.IsFailure)
            {
                return Results.BadRequest(new { error = parsedFamily.Error });
            }

            if (parsedFamily.Value.IsDefault)
            {
                return EndpointRefusals.Refused(
                    "CannotRemoveDefaultSession",
                    "The primary session family cannot be removed here; remove the account instead.");
            }

            AccountEmail target = parsedEmail.Value;
            SessionFamilyId family = parsedFamily.Value;
            string accountFolder = profiles.FolderPathFor(target);
            string slotPath = sessionFamilies.SlotPathFor(target, family);

            IDisposable? permit = null;
            try
            {
                try
                {
                    permit = await gate.AcquireAsync(options.MutationGateTimeout, cancellationToken);
                }
                catch (TimeoutException)
                {
                    return EndpointRefusals.Refused("MutationInProgress", "Another credential change is in progress; try again in a moment.");
                }

                if (logins.IsRunningAgainst(slotPath))
                {
                    return EndpointRefusals.Refused(
                        "LoginInProgress",
                        "A login is currently running for session " + family.Value + "; finish it or let it expire first.");
                }

                if (!Directory.Exists(slotPath))
                {
                    return Results.NotFound(new { error = "no session family " + family.Value + " exists for " + target.Value });
                }

                WindowsHold hold = await WindowsHoldResolver.ReadAsync(stateFile, pairs, profiles, liveOwner, cancellationToken, slots.LocalMachine);
                bool hasCredentials = ProfileFolderStore.HasCredentials(slotPath);
                SlotSnapshot? snapshot = await slots.ReadAsync(target, slotPath, hasCredentials, hold, cancellationToken, family);
                bool heldOnWindows = hold.Account == target && hold.EffectiveSessionFamily == family;
                if (heldOnWindows
                    || snapshot is { State: SlotState.HeldHere or SlotState.HeldElsewhere }
                    || File.Exists(HolderRecordFile.PathIn(slotPath)))
                {
                    return EndpointRefusals.Refused(
                        "SessionFamilyHeld",
                        "Session " + family.Value + " is currently held live; switch that target away first.");
                }

                if (snapshot is { State: SlotState.InTransit } || sessionFamilies.HasTransitFile(slotPath))
                {
                    return EndpointRefusals.Refused(
                        "SlotInTransit",
                        "Session " + family.Value + " is in transit; wait for the hand-off to settle first.");
                }

                if (await slots.ReadSupersededAsync(target, slotPath, hasCredentials, hold, cancellationToken) is { Stale: false })
                {
                    return EndpointRefusals.Refused(
                        "SupersededFamilyStanding",
                        "Session " + family.Value + " still records a superseded login on another side; quarantine or switch that side away before removing it.");
                }

                CancellationToken committed = CancellationToken.None;
                if (recovery.HasRecoveryFor(slotPath) && !await recovery.RestoreAsync(slotPath, committed))
                {
                    return EndpointRefusals.Refused(
                        "StrandedInRecovery",
                        "Session " + family.Value + " has rotated credentials in the recovery directory that could not be restored; resolve recovery before removing it.");
                }

                bool hasPair = ProfileFolderStore.HasCredentials(slotPath);
                bool loggedOut = false;
                if (hasPair && (logout ?? true))
                {
                    Result<Unit, string> logoutResult = await cli.LogoutAsync(slotPath, committed);
                    if (logoutResult.IsFailure)
                    {
                        return EndpointRefusals.Refused(
                            "LogoutFailed",
                            "Session " + family.Value + " could not be logged out, so its folder was kept: " + logoutResult.Error
                            + " Retry, or remove with logout=false to delete the folder without running claude auth logout.");
                    }

                    loggedOut = true;
                }

                Result<Unit, string> deleted = sessionFamilies.DeleteIdleFamily(accountFolder, family);
                return deleted.IsFailure
                    ? EndpointRefusals.Refused("SessionFamilyDeleteFailed", deleted.Error)
                    : Results.Ok(new { removed = true, email = target.Value, familyId = family.Value, loggedOut });
            }
            finally
            {
                permit?.Dispose();
            }
        });
    }

    internal static async Task<IReadOnlyList<string>> ReadActiveHolderLabelsAsync(
        AccountEmail target,
        ProfileFolderStore profiles,
        ClaudeStateFile stateFile,
        ICredentialPairStore pairs,
        SharedStoreSlots slots,
        LiveOwnerRecord liveOwner,
        CancellationToken cancellationToken)
    {
        WindowsHold hold = await WindowsHoldResolver.ReadAsync(stateFile, pairs, profiles, liveOwner, cancellationToken, slots.LocalMachine);
        string accountFolder = profiles.FolderPathFor(target);
        IReadOnlyList<SessionFamilySlotDetail> familySlots = await SessionFamilyStore.ReadSlotsAsync(
            target, accountFolder, hold, slots, cancellationToken);
        List<string> labels = [];
        if (familySlots.Any(static slot => slot.EffectiveState == SlotState.HeldHere))
        {
            labels.Add(SessionFamilyStore.HolderDisplayLabel(PeerV2ImportHandler.LocalSideName));
        }

        foreach (SessionFamilySlotDetail slot in familySlots
            .Where(static slot => slot.EffectiveState == SlotState.HeldElsewhere && slot.HeldBy is not null)
            .OrderBy(static slot => slot.HeldByMachine?.Value ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(static slot => slot.HeldBy!.Value.Value, StringComparer.Ordinal))
        {
            string sideLabel = SessionFamilyStore.HolderDisplayLabel(slot.HeldBy!.Value);
            string label = slot.HeldByMachine is { } remoteMachine
                ? remoteMachine.Value + " \u00B7 " + sideLabel
                : sideLabel;
            if (!labels.Contains(label, StringComparer.OrdinalIgnoreCase))
            {
                labels.Add(label);
            }
        }

        return labels;
    }
}
