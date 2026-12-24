using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Routing;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Dashboard;

internal sealed partial class DashboardAssembler
{
    private sealed record BuiltCard(AccountCardView Shown, AccountStanding Standing, bool HasUsableParkedFamily);

    private sealed record LiveSeat(
        AccountEmail Email,
        OAuthAccountBlock? Account,
        CredentialPair? Pair,
        bool Unreadable,
        (UsageSnapshot? Observed, string? Note) Statusline);

    private sealed record AccountSeat(AccountEmail Email, bool IsLive, bool HasCredentials, string? Folder, CardSessionSummary Sessions)
    {
        public UsageSnapshot? Observed { get; init; }

        public string? Note { get; init; }

        public DateTimeOffset? LoginExpiresAt { get; init; }

        public DateTimeOffset? LoggedInAt { get; init; }

        public bool LoginDead { get; init; }

        public bool LoginPaused { get; init; }
    }

    private async Task<BuiltCard> LiveCardAsync(
        LiveSeat live,
        IReadOnlyList<ParkedProfile> parked,
        CardContext context,
        FleetDashboardSnapshot fleet,
        CancellationToken cancellationToken)
    {
        string? ownFolder = parked.FirstOrDefault(profile => profile.Email == live.Email)?.FolderPath;
        if (live.Statusline.Observed is UsageSnapshot observed)
        {
            _quota.RecordObservation(observed);
        }

        CardSessionSummary sessions = await _sessionFamilyAssembler.ReadAsync(
            live.Email, ownFolder ?? _profiles.FolderPathFor(live.Email), context, cancellationToken);
        AccountSeat seat = new(live.Email, IsLive: true, live.Pair is not null || live.Unreadable, ownFolder, sessions)
        {
            Observed = live.Statusline.Observed,
            Note = live.Statusline.Note,
            LoginExpiresAt = live.Pair?.LoginExpiresAt,
            LoggedInAt = live.Account?.ProfileFetchedAt,
        };
        return Card(seat, context, fleet);
    }

    private async Task<BuiltCard> ParkedCardAsync(
        ParkedProfile profile,
        CardContext context,
        FleetDashboardSnapshot fleet,
        CancellationToken cancellationToken)
    {
        CredentialPair? parkedPair = await ReadParkedPairAsync(profile, cancellationToken);
        CardSessionSummary sessions = await _sessionFamilyAssembler.ReadAsync(profile.Email, profile.FolderPath, context, cancellationToken);
        CredentialPair? effectivePair = sessions.UsableParkedPair ?? parkedPair;
        bool loginRejected = _quota.IsLoginRejected(profile.Email, effectivePair?.Fingerprint);
        AccountSeat seat = new(
            profile.Email, IsLive: false, profile.HasCredentials || sessions.ParkedSessionCount > 0, profile.FolderPath, sessions)
        {
            LoginExpiresAt = effectivePair?.LoginExpiresAt,
            LoggedInAt = profile.Account?.ProfileFetchedAt,
            LoginDead = loginRejected,
            LoginPaused = !loginRejected && _quota.IsLoginDead(profile.Email, effectivePair?.Fingerprint, context.CapturedAt),
        };
        return Card(seat, context, fleet);
    }

    private async Task<BuiltCard> FolderlessCardAsync(
        AccountEmail email,
        CardContext context,
        FleetDashboardSnapshot fleet,
        CancellationToken cancellationToken)
    {
        string folder = _profiles.FolderPathFor(email);
        CardSessionSummary sessions = await _sessionFamilyAssembler.ReadAsync(email, folder, context, cancellationToken);
        AccountSeat seat = new(email, IsLive: false, sessions.ParkedSessionCount > 0, folder, sessions)
        {
            LoginExpiresAt = sessions.UsableParkedPair?.LoginExpiresAt,
        };
        return Card(seat, context, fleet);
    }

    private List<AccountCardView> ArrangeCards(List<BuiltCard> built, CardContext context, FleetDashboardSnapshot fleet)
    {
        var byStanding = built.ToDictionary(
            static card => card.Standing,
            (IEqualityComparer<AccountStanding>)ReferenceEqualityComparer.Instance);
        return
        [
            .. AccountAvailability
                .Arrange([.. built.Select(static card => card.Standing)], context.CapturedAt)
                .Select(arranged => EnrichCardWithFleet(
                    byStanding[arranged.Standing].Shown with
                    {
                        Standing = Wire(arranged.Key.Standing),
                        NextResetAt = arranged.Key.NextResetAt,
                        LimitedModel = arranged.Key.LimitedModel,
                    },
                    arranged.Standing.Email,
                    context.Sides,
                    fleet,
                    context.CliLoggedOut,
                    _slots.Enabled,
                    byStanding[arranged.Standing].HasUsableParkedFamily)),
        ];
    }

    private BuiltCard Card(AccountSeat seat, CardContext context, FleetDashboardSnapshot fleet)
    {
        AccountEmail email = seat.Email;
        SlotSnapshot? slot = seat.Sessions.PrimarySlot;
        WslSideState? holder = Holder(slot, context.Sides, fleet);
        WslSideState? holderOfAccount = holder is { Online: true } && holder.LiveAccount == email ? holder : null;
        bool heldElsewhere = slot?.State == SlotState.HeldElsewhere;
        bool heldAway = seat.Sessions.AnyFamilyHeldElsewhere;
        MergedUsage? merged = _quota.MergedFor(email, seat.Observed);
        string? note = seat.Note;
        DateTimeOffset? loginExpiresAt = seat.LoginExpiresAt;
        if (heldElsewhere && !seat.IsLive)
        {
            string side = Named(slot, holder, fleet);
            note = "in use by " + side + "; figures come from " + side + " sessions and from Refresh";
            loginExpiresAt = holderOfAccount?.LoginExpiresAt;
        }

        string? liveOn = seat.IsLive ? null : context.Sides.FirstOrDefault(side => side.Online && side.LiveAccount == email)?.Side.Value;
        RosterEntry? entry = context.Roster.Find(email);
        RefreshStateView refresh = ApplyRemoteHolderRefreshNote(
            Refresh(email, seat.Folder),
            seat.Sessions.HeldElsewhereRecord ?? slot?.Record,
            fleet);
        bool stranded = refresh.State == Kebab(RefreshOutcomeKind.Stranded);
        bool hasUsableParkedFamily = !context.CliLoggedOut && seat.Sessions.HasUsableParkedFamily;
        IReadOnlyList<string>? profileSharedWith = SharedProfileWith(context.Roster, email);
        string? loggedOutOn = heldElsewhere && holderOfAccount is { LiveLoginDead: true } ? holderOfAccount.Side.Value : null;

        return new BuiltCard(
            new AccountCardView(
                email.Value,
                seat.IsLive,
                seat.HasCredentials,
                seat.Folder,
                Usage(merged, context.CapturedAt),
                note,
                NoteLoginState(refresh, seat, liveOn, entry),
                View(entry, _laneCatalog.IsKeyedNow, context.CapturedAt),
                LoginExpiresAt: loginExpiresAt,
                LoggedInAt: seat.LoggedInAt,
                LoginDead: seat.LoginDead && !stranded,
                LoginPaused: seat.LoginPaused && !stranded,
                LiveOn: liveOn,
                Slot: Word(slot),
                Chip: Chip(slot, holder, fleet),
                CanSwitchHere: !seat.IsLive && hasUsableParkedFamily,
                HeldAway: heldAway,
                OfferedTo: hasUsableParkedFamily ? SidesToOffer(email, context.Sides) : [],
                CliLoggedOut: seat.IsLive ? context.CliLoggedOutSentence : LoggedOutOnSide(loggedOutOn),
                LoggedOutOn: loggedOutOn,
                BrowserProfileWarning: SharedProfileWarning(entry, profileSharedWith),
                SessionFamilyCount: seat.Sessions.SessionFamilyCount,
                ParkedSessionCount: seat.Sessions.ParkedSessionCount,
                ActiveHolders: seat.Sessions.ActiveHolders,
                IsMultiActive: seat.Sessions.IsMultiActive,
                SessionFamilies: seat.Sessions.SessionFamilies,
                BrowserProfileSharedWith: profileSharedWith),
            new AccountStanding(
                email,
                seat.IsLive,
                entry?.Paused ?? false,
                seat.HasCredentials,
                merged?.Merged,
                loginExpiresAt,
                HeldElsewhere: heldAway && !hasUsableParkedFamily),
            hasUsableParkedFamily);
    }

    private IReadOnlyList<string> SidesToOffer(AccountEmail email, IReadOnlyList<WslSideState> sides) =>
        [.. sides
            .Where(side => _slots.Enabled && side.Online && side.LiveAccount != email)
            .Select(static side => side.Side.Value)];

    private static RefreshStateView NoteLoginState(RefreshStateView refresh, AccountSeat seat, string? liveOn, RosterEntry? entry)
    {
        if (refresh.State == Kebab(RefreshOutcomeKind.Stranded))
        {
            return refresh;
        }

        if (liveOn is not null && seat.LoginDead)
        {
            return refresh with { Message = RefreshMessages.LoginDeadLiveOn(liveOn) };
        }

        if (!seat.LoginPaused)
        {
            return refresh;
        }

        if (liveOn is not null)
        {
            return refresh with { Message = RefreshMessages.LoginPausedLiveOn(liveOn) };
        }

        return new RefreshStateView(
            Kebab(RefreshOutcomeKind.LoginDead),
            entry is { Paused: true } ? RefreshMessages.LoginPausedOnRoster : RefreshMessages.LoginPresumedDead,
            RetryAt: null);
    }

    private static string? LoggedOutOnSide(string? side) =>
        side is null ? null : "The CLI on " + side + " logged out of this account; log in again.";

    private static IReadOnlyList<string>? SharedProfileWith(Roster roster, AccountEmail email) =>
        roster.SharedBrowserProfileWith(email) is { Count: > 0 } others
            ? [.. others.Select(static other => other.Value)]
            : null;

    private static string? SharedProfileWarning(RosterEntry? entry, IReadOnlyList<string>? sharedWith) =>
        sharedWith is null || entry is { AcknowledgeSharedBrowserProfile: true }
            ? null
            : "Shares browser profile with " + string.Join(", ", sharedWith) + "; change one in Edit roster settings and notes.";

    private static string? Word(SlotSnapshot? slot) => slot?.State switch
    {
        null => null,
        SlotState.Parked => "parked",
        SlotState.HeldHere => "held-here",
        SlotState.HeldElsewhere => "held-elsewhere",
        SlotState.InTransit => "in-transit",
        _ => "never-logged-in",
    };

    private async Task<CredentialPair?> ReadParkedPairAsync(ParkedProfile profile, CancellationToken cancellationToken)
    {
        if (!profile.HasCredentials)
        {
            return null;
        }

        try
        {
            CredentialPair? pair = await _pairs.ReadParkedAsync(profile.FolderPath, cancellationToken);
            ForgetUnreadable(profile.FolderPath);
            return pair;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            WarnUnreadableOnce(profile.FolderPath, exception.Message, live: false);
            return null;
        }
    }
}
