using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota.State;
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

internal static class SessionFamilyEndpoints
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder mutations = routes.MapGroup("/api").AddEndpointFilter<SameOriginMutationFilter>();

        mutations.MapPost("/accounts/{email}/sessions/login", LoginAsync);
        mutations.MapDelete("/accounts/{email}/sessions/{familyId}", RemoveAsync);
    }

    private sealed record RemovalServices(
        ProfileFolderStore Profiles,
        SessionFamilyStore SessionFamilies,
        ClaudeStateFile StateFile,
        ICredentialPairStore Pairs,
        IClaudeCliLogout Cli,
        RecoveryFiles Recovery,
        SharedStoreSlots Slots,
        ILoginSessionRunner Logins,
        CredentialMutationGate Gate,
        SwitchOptions Options,
        LiveOwnerRecord LiveOwner);

    private sealed record FamilySlot(AccountEmail Account, SessionFamilyId Family, string Path);

    private static async Task<IResult> LoginAsync(
        string email,
        bool? replace,
        RosterFile rosterFile,
        ISessionFamilyLoginRunner runner,
        IBrowserLauncher browsers,
        CancellationToken cancellationToken)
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

        Result<LoginSession, SessionFamilyLoginError> started = await runner.StartSessionFamilyAsync(
            target,
            familyId: null,
            replace: replace == true,
            cancellationToken);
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
    }

    private static async Task<IResult> RemoveAsync(
        string email,
        string familyId,
        bool? logout,
        [AsParameters] RemovalServices services,
        CancellationToken cancellationToken)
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

        FamilySlot slot = new(
            parsedEmail.Value,
            parsedFamily.Value,
            services.SessionFamilies.SlotPathFor(parsedEmail.Value, parsedFamily.Value));
        using IDisposable? permit = await services.Gate.TryAcquireAsync(services.Options.MutationGateTimeout, cancellationToken);
        if (permit is null)
        {
            return EndpointRefusals.MutationInProgress();
        }

        return await RefusalToRemoveAsync(slot, services, cancellationToken)
            ?? await LogOutAndDeleteAsync(slot, logout ?? true, services);
    }

    private static async Task<IResult?> RefusalToRemoveAsync(FamilySlot slot, RemovalServices services, CancellationToken cancellationToken)
    {
        string session = "Session " + slot.Family.Value;
        if (services.Logins.IsRunningAgainst(slot.Path))
        {
            return EndpointRefusals.Refused(
                "LoginInProgress",
                "A login is currently running for session " + slot.Family.Value + "; finish it or let it expire first.");
        }

        if (!Directory.Exists(slot.Path))
        {
            return Results.NotFound(new { error = "no session family " + slot.Family.Value + " exists for " + slot.Account.Value });
        }

        WindowsHold hold = await WindowsHoldResolver.ReadAsync(
            services.StateFile, services.Pairs, services.Profiles, services.LiveOwner, services.Slots.LocalMachine, cancellationToken);
        bool hasCredentials = ProfileFolderStore.HasCredentials(slot.Path);
        SlotSnapshot? snapshot = await services.Slots.ReadAsync(slot.Account, slot.Path, hasCredentials, hold, cancellationToken, slot.Family);
        if ((hold.Account == slot.Account && hold.EffectiveSessionFamily == slot.Family)
            || snapshot is { State: SlotState.HeldHere or SlotState.HeldElsewhere }
            || File.Exists(HolderRecordFile.PathIn(slot.Path)))
        {
            return EndpointRefusals.Refused(
                "SessionFamilyHeld",
                session + " is currently held live; switch that target away first.");
        }

        if (snapshot is { State: SlotState.InTransit } || services.SessionFamilies.HasTransitFile(slot.Path))
        {
            return EndpointRefusals.Refused(
                "SlotInTransit",
                session + " is in transit; wait for the hand-off to settle first.");
        }

        return await services.Slots.ReadSupersededAsync(slot.Account, slot.Path, hasCredentials, hold, cancellationToken) is { Stale: false }
            ? EndpointRefusals.Refused(
                "SupersededFamilyStanding",
                session + " still records a superseded login on another side; quarantine or switch that side away before removing it.")
            : null;
    }

    private static async Task<IResult> LogOutAndDeleteAsync(FamilySlot slot, bool logout, RemovalServices services)
    {
        CancellationToken committed = CancellationToken.None;
        if (services.Recovery.HasRecoveryFor(slot.Path) && !await services.Recovery.RestoreAsync(slot.Path, committed))
        {
            return EndpointRefusals.Refused(
                "StrandedInRecovery",
                "Session " + slot.Family.Value + " has rotated credentials in the recovery directory that could not be restored; resolve recovery before removing it.");
        }

        bool loggedOut = logout && ProfileFolderStore.HasCredentials(slot.Path);
        if (loggedOut)
        {
            Result<Unit, string> logoutResult = await services.Cli.LogoutAsync(slot.Path, committed);
            if (logoutResult.IsFailure)
            {
                return EndpointRefusals.Refused(
                    "LogoutFailed",
                    "Session " + slot.Family.Value + " could not be logged out, so its folder was kept: " + logoutResult.Error
                    + " Retry, or remove with logout=false to delete the folder without running claude auth logout.");
            }
        }

        Result<Unit, string> deleted = services.SessionFamilies.DeleteIdleFamily(services.Profiles.FolderPathFor(slot.Account), slot.Family);
        return deleted.IsFailure
            ? EndpointRefusals.Refused("SessionFamilyDeleteFailed", deleted.Error)
            : Results.Ok(new { removed = true, email = slot.Account.Value, familyId = slot.Family.Value, loggedOut });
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
        WindowsHold hold = await WindowsHoldResolver.ReadAsync(stateFile, pairs, profiles, liveOwner, slots.LocalMachine, cancellationToken);
        string accountFolder = profiles.FolderPathFor(target);
        IReadOnlyList<SessionFamilySlotDetail> familySlots = await SessionFamilySlotReader.ReadSlotsAsync(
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
