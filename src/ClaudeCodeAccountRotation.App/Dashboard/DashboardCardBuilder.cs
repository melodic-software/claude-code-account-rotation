using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Routing;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Dashboard;

internal sealed record BuiltCard(
    AccountCardView Shown,
    AccountEmail Email,
    IReadOnlyList<UsageLimit> Limits,
    RosterEntry? Roster,
    bool HasUsableParkedFamily);

internal sealed record LiveSeat(
    AccountEmail Email,
    OAuthAccountBlock? Account,
    CredentialPair? Pair,
    bool Unreadable,
    (UsageSnapshot? Observed, string? Note) Statusline);

internal sealed class DashboardCardBuilder
{
    private readonly ICredentialPairStore _pairs;
    private readonly ProfileFolderStore _profiles;
    private readonly RecoveryFiles _recovery;
    private readonly SharedStoreSlots _slots;
    private readonly QuotaState _quota;
    private readonly LaneCatalogStore _laneCatalog;
    private readonly SessionFamilyAssembler _sessionFamilyAssembler;
    private readonly Action<string, string> _warnUnreadableParked;
    private readonly Action<string> _forgetUnreadable;

    public DashboardCardBuilder(
        AccountFiles files,
        LaneCatalogStore laneCatalog,
        QuotaState quota,
        Action<string, string> warnUnreadableParked,
        Action<string> forgetUnreadable)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(laneCatalog);
        ArgumentNullException.ThrowIfNull(quota);
        ArgumentNullException.ThrowIfNull(warnUnreadableParked);
        ArgumentNullException.ThrowIfNull(forgetUnreadable);
        _pairs = files.Pairs;
        _profiles = files.Profiles;
        _recovery = files.Recovery;
        _slots = files.Slots;
        _quota = quota;
        _laneCatalog = laneCatalog;
        _sessionFamilyAssembler = new SessionFamilyAssembler(files.Pairs, files.Slots, files.Recovery, quota);
        _warnUnreadableParked = warnUnreadableParked;
        _forgetUnreadable = forgetUnreadable;
    }

    public async Task<BuiltCard> LiveCardAsync(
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

    public async Task<BuiltCard> ParkedCardAsync(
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

    public async Task<BuiltCard> FolderlessCardAsync(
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

    public (List<AccountCardView> Cards, List<FleetHolder> ActiveHolders, CiRecommendationsView CiRecommendations) ArrangeCards(
        List<BuiltCard> built,
        CardContext context,
        FleetDashboardSnapshot fleet,
        CiSpareRules spareRules)
    {
        List<(BuiltCard Built, AccountCardView Enriched)> enriched =
        [
            .. built.Select(card => (
                card,
                DashboardFleetProjection.EnrichCardWithFleet(
                    new RemoteSwitchSource(card.Shown, card.Email, context.CliLoggedOut, card.HasUsableParkedFamily),
                    context.Sides,
                    fleet,
                    _slots.Enabled))),
        ];

        List<FleetHolder> activeHolders = DashboardFleetProjection.CollectActiveFleetHolders([.. enriched.Select(static item => item.Enriched)], fleet);
        Dictionary<AccountEmail, int> rosterOrder = [];
        for (int index = 0; index < context.Roster.Entries.Count; index++)
        {
            rosterOrder[context.Roster.Entries[index].Email] = index;
        }

        List<BurnCandidate> candidates = [with(enriched.Count)];
        Dictionary<BurnCandidate, AccountCardView> byCandidate = [with(ReferenceEqualityComparer.Instance)];
        foreach ((BuiltCard card, AccountCardView shown) in enriched)
        {
            BurnCandidate candidate = ToBurnCandidate(card, shown, context.CapturedAt, rosterOrder, _quota);
            candidates.Add(candidate);
            byCandidate[candidate] = shown;
        }

        BurnPolicy displayPolicy = new(BurnNowWindowHours: spareRules.Burn?.BurnNowWindowHours ?? BurnPolicy.DefaultBurnNowWindowHours);
        IReadOnlyList<BurnRankedAccount> ranked = BurnOrderPlanner.RankBurnOrder(
            candidates,
            activeHolders,
            context.CapturedAt,
            displayPolicy);

        List<AccountCardView> cards = [with(ranked.Count)];
        for (int index = 0; index < ranked.Count; index++)
        {
            BurnRankedAccount item = ranked[index];
            cards.Add(byCandidate[item.Candidate] with
            {
                Standing = DashboardAssembler.Wire(item.Standing),
                NextResetAt = item.NextResetAt,
                LimitedModel = item.LimitedModel,
                IsBurnNow = item.IsBurnNow,
                BurnOrderRank = index + 1,
                IsInUse = item.IsInUse,
            });
        }

        CiRecommendationsView ciRecommendations = BuildCiRecommendations(
            candidates,
            activeHolders,
            context.CapturedAt,
            spareRules.Burn);

        return (cards, activeHolders, ciRecommendations);
    }

    private sealed record AccountSeat(AccountEmail Email, bool IsLive, bool HasCredentials, string? Folder, CardSessionSummary Sessions)
    {
        public UsageSnapshot? Observed { get; init; }

        public string? Note { get; init; }

        public DateTimeOffset? LoginExpiresAt { get; init; }

        public DateTimeOffset? LoggedInAt { get; init; }

        public bool LoginDead { get; init; }

        public bool LoginPaused { get; init; }
    }

    private static BurnCandidate ToBurnCandidate(
        BuiltCard card,
        AccountCardView shown,
        DateTimeOffset capturedAt,
        Dictionary<AccountEmail, int> rosterOrder,
        QuotaState quota)
    {
        bool loginExpired = shown.LoginExpiresAt is DateTimeOffset expiresAt && expiresAt <= capturedAt;
        bool stranded = string.Equals(shown.Refresh.State, DashboardAssembler.Kebab(RefreshOutcomeKind.Stranded), StringComparison.Ordinal);
        bool hasUsableCredentials =
            (shown.HasCredentials || shown.PeerPullAvailableFrom is not null)
            && !shown.LoginDead
            && !loginExpired
            && !stranded;
        RefreshFailureReason refreshFailure = stranded
            ? RefreshFailureReason.Stranded
            : quota.DisqualifyingFailureFor(card.Email);

        return new BurnCandidate(
            card.Email,
            IsPaused: card.Roster?.Paused ?? false,
            Limits: card.Limits,
            HasCredentials: hasUsableCredentials,
            IsLive: shown.IsLive && shown.CliLoggedOut is null,
            HeldElsewhere: false,
            CliLoggedOut: shown.CliLoggedOut is not null,
            HasStoredCiToken: card.Roster?.CiTokenStoredOn is not null,
            HasStoredApiKey: card.Roster?.ConsoleApiKeySetOn is not null,
            ApiCreditExhausted: card.Roster is RosterEntry entry && ApiCreditPool.IsExhausted(entry, capturedAt),
            RosterOrder: rosterOrder.TryGetValue(card.Email, out int order) ? order : int.MaxValue,
            InUse: shown.IsLive || shown.HeldAway,
            SubscriptionStatus: card.Roster?.SubscriptionStatus ?? SubscriptionStatus.Active,
            RefreshFailure: refreshFailure,
            UsageCapturedAt: shown.Usage.CapturedAt);
    }

    private static CiRecommendationsView BuildCiRecommendations(
        IReadOnlyList<BurnCandidate> candidates,
        IReadOnlyList<FleetHolder> activeHolders,
        DateTimeOffset capturedAt,
        BurnPolicy? burnPolicy)
    {
        CiRolePicksView PicksFor(ConflictPolicy conflictPolicy) => new(
            KeyedAccount: BurnOrderPlanner.SelectNextCiAccount(
                candidates,
                activeHolders,
                capturedAt,
                new CiSpareRules(conflictPolicy, burnPolicy),
                new CiSecretNeeds(CiToken: true, ApiKey: true))?.Value,
            TokenOnlyAccount: BurnOrderPlanner.SelectNextCiAccount(
                candidates,
                activeHolders,
                capturedAt,
                new CiSpareRules(conflictPolicy, burnPolicy),
                new CiSecretNeeds(CiToken: true, ApiKey: false))?.Value);

        return new CiRecommendationsView(
            AvoidLiveHolders: PicksFor(ConflictPolicy.AvoidLiveHolders),
            AllowLiveOverlap: PicksFor(ConflictPolicy.AllowOverlap));
    }

    private BuiltCard Card(AccountSeat seat, CardContext context, FleetDashboardSnapshot fleet)
    {
        AccountEmail email = seat.Email;
        SlotSnapshot? slot = seat.Sessions.PrimarySlot;
        WslSideState? holder = DashboardFleetProjection.Holder(slot, context.Sides, fleet);
        WslSideState? holderOfAccount = holder is { Online: true } && holder.LiveAccount == email ? holder : null;
        bool heldElsewhere = slot?.State == SlotState.HeldElsewhere;
        bool heldAway = seat.Sessions.AnyFamilyHeldElsewhere;
        MergedUsage? merged = _quota.MergedFor(email, seat.Observed);
        string? note = seat.Note;
        DateTimeOffset? loginExpiresAt = seat.LoginExpiresAt;
        if (heldElsewhere && !seat.IsLive)
        {
            string side = DashboardFleetProjection.Named(slot, holder, fleet);
            note = "in use by " + side + "; figures come from " + side + " sessions and from Refresh";
            loginExpiresAt = holderOfAccount?.LoginExpiresAt;
        }

        string? liveOn = seat.IsLive ? null : context.Sides.FirstOrDefault(side => side.Online && side.LiveAccount == email)?.Side.Value;
        RosterEntry? entry = context.Roster.Find(email);
        RefreshStateView refresh = DashboardFleetProjection.ApplyRemoteHolderRefreshNote(
            Refresh(email, seat.Folder),
            seat.Sessions.HeldElsewhereRecord ?? slot?.Record,
            fleet);
        bool stranded = refresh.State == DashboardAssembler.Kebab(RefreshOutcomeKind.Stranded);
        bool hasUsableParkedFamily = !context.CliLoggedOut && seat.Sessions.HasUsableParkedFamily;
        IReadOnlyList<string>? profileSharedWith = SharedProfileWith(context.Roster, email);
        string? loggedOutOn = heldElsewhere && holderOfAccount is { LiveLoginDead: true } ? holderOfAccount.Side.Value : null;

        return new BuiltCard(
            new AccountCardView(
                email.Value,
                seat.IsLive,
                seat.HasCredentials,
                seat.Folder,
                DashboardAssembler.Usage(merged, context.CapturedAt),
                note,
                NoteLoginState(refresh, seat, liveOn, entry),
                DashboardAssembler.View(entry, _laneCatalog.IsKeyedNow, context.CapturedAt),
                LoginExpiresAt: loginExpiresAt,
                LoggedInAt: seat.LoggedInAt,
                LoginDead: seat.LoginDead && !stranded,
                LoginPaused: seat.LoginPaused && !stranded,
                LiveOn: liveOn,
                Slot: Word(slot),
                Chip: DashboardFleetProjection.Chip(slot, holder, fleet),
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
            email,
            merged?.Merged.Limits ?? [],
            entry,
            hasUsableParkedFamily);
    }

    private RefreshStateView Refresh(AccountEmail email, string? folder)
    {
        if (folder is string stranded && _recovery.HasRecoveryFor(stranded))
        {
            return new RefreshStateView(
                DashboardAssembler.Kebab(RefreshOutcomeKind.Stranded),
                RefreshMessages.Stranded,
                RetryAt: null,
                FailureReason: RefreshFailureReasons.ToWireCode(RefreshFailureReason.Stranded),
                RecordedAt: _quota.OutcomeFor(email)?.RecordedAt,
                RecoveryHint: RefreshMessages.RecoveryHintFor(RefreshFailureReason.Stranded));
        }

        return DashboardAssembler.Refresh(_quota.OutcomeFor(email));
    }

    private IReadOnlyList<string> SidesToOffer(AccountEmail email, IReadOnlyList<WslSideState> sides) =>
        [.. sides
            .Where(side => _slots.Enabled && side.Online && side.LiveAccount != email)
            .Select(static side => side.Side.Value)];

    private static RefreshStateView NoteLoginState(RefreshStateView refresh, AccountSeat seat, string? liveOn, RosterEntry? entry)
    {
        if (refresh.State == DashboardAssembler.Kebab(RefreshOutcomeKind.Stranded))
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
            DashboardAssembler.Kebab(RefreshOutcomeKind.LoginDead),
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
            _forgetUnreadable(profile.FolderPath);
            return pair;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _warnUnreadableParked(profile.FolderPath, exception.Message);
            return null;
        }
    }
}
