using System.Text;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Routing;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Dashboard;

/// <summary>
/// Builds the page's model from three sources that only partly overlap: the
/// live directory, the profile folders on disk, and the roster the operator
/// edits. An account gets one card whichever of the three it appears in, so a
/// roster entry that has never been logged in still shows up (as "needs
/// login") and a folder that predates the roster still shows up (with Adopt
/// offered). Every read first repairs a state file a session wrote a stale
/// block back into, so the page never shows the outgoing account as live for
/// long. The cards come out in the order the accounts free up, which is the Core
/// availability order and not one computed here; the ranked queue of switch
/// candidates, a filter and a truncation over that same order, joins later.
/// </summary>
internal sealed partial class DashboardAssembler(
    ClaudeStateFile stateFile,
    ICredentialPairStore pairs,
    ProfileFolderStore profiles,
    RosterFile rosterFile,
    RateLimitsTeeFileReader tee,
    LiveDirectorySwitch executor,
    DashboardState state,
    QuotaState quota,
    RecoveryFiles recovery,
    SharedStoreSlots slots,
    WslSwitch coordinator,
    SwitchOptions options,
    TimeProvider timeProvider,
    IClaudeCliAuthStatus authStatus,
    CliLogoutMonitor cliLogout,
    LaneCatalogStore laneCatalog,
    ILogger<DashboardAssembler> logger,
    ApiKeyAutoRotationCoordinator? apiKeyAutoRotation = null,
    SubscriptionTierPolicy? tierPolicy = null,
    ClaudeCodeAccountRotationConfiguration? configuration = null,
    PeerTelemetryCache? peerTelemetryCache = null,
    RemotePeerRegistry? remotePeerRegistry = null,
    FleetRuntimeConfig? fleetRuntimeConfig = null,
    CiLaneAttributionStore? ciLaneAttribution = null)
{
    private readonly SubscriptionTierPolicy _tierPolicy = tierPolicy ?? SubscriptionTierPolicy.Default;
    private readonly SessionFamilyAssembler _sessionFamilyAssembler = new(pairs, slots, recovery, quota);
    private readonly LiveOwnerRecord _liveOwner = new(options.AppDataDirectory, timeProvider, logger);
    /// <summary>
    /// The live e-mail whose adopt-live seat was already judged, and whether
    /// that judgment was a refusal. One reference, swapped whole, so a poll
    /// cannot pair one e-mail with another poll's verdict.
    /// </summary>
    private LiveSeatJudgment? _liveSeatJudgment;

    /// <summary>
    /// Folders whose credential file has already produced one unreadable warning.
    /// A stuck file must not log on every ten-second poll. A later successful
    /// read removes the folder, so a new failure warns once.
    /// </summary>
    private readonly Lock _unreadableWarningGate = new();

    private readonly HashSet<string> _unreadableFoldersWarned = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private const string AdoptSentence = "Click Adopt to put the live account on the roster.";

    private const string LoginSentence = "Click Log in on the account that needs a login.";

    private const string AddSentence = "Use Add an account, then Login.";

    /// <summary>
    /// How long a CLI tier judgment stands. The adopt route reads the CLI
    /// again on every click, so a process-lifetime memory would keep naming
    /// Adopt after the same address became Enterprise, or Add after it became
    /// Max. A minute is long enough that the ten-second poll does not spawn
    /// the CLI every time, and short enough that the sentence catches the
    /// route. A change to <c>organizationRateLimitTier</c> drops the memory
    /// immediately, without waiting out the minute.
    /// </summary>
    internal static readonly TimeSpan LiveSeatJudgmentLifetime = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The roster entry as the page reads it, with each role keyed by
    /// <paramref name="keyed"/>: <see cref="LaneCatalogStore.IsKeyedNow"/> at
    /// every caller, so no card view keys a role differently from the dashboard.
    /// </summary>
    public static RosterEntryView? View(RosterEntry? entry, Func<CiRole, bool> keyed, DateTimeOffset? now = null)
    {
        if (entry is null)
        {
            return null;
        }

        DateTimeOffset reference = now ?? TimeProvider.System.GetUtcNow();
        DateTimeOffset? resetsAt = ApiCreditPool.NextResetIfExhausted(entry, reference);
        CiTokenSecretView? ciTokenSecret = null;
        if (entry.CiTokenSecret is CiTokenSecret secret)
        {
            ciTokenSecret = new CiTokenSecretView(
                secret.Name,
                secret.Scope == CiSecretScope.Repository ? secret.Owner : null,
                secret.Scope == CiSecretScope.Organization ? secret.Owner : null);
        }

        return new RosterEntryView(
            entry.Email.Value,
            entry.Alias,
            entry.Browser?.ToString().ToLowerInvariant(),
            entry.BrowserProfileDirectory,
            entry.Paused,
            entry.Notes,
            entry.CiTokenGeneratedOn,
            ciTokenSecret,
            [.. entry.CiRoles.Select(assignment => new CiRoleView(
                assignment.Role.Name,
                assignment.Role.Prefix,
                assignment.Role.Scope == CiSecretScope.Repository ? assignment.Role.Owner : null,
                assignment.Role.Scope == CiSecretScope.Organization ? assignment.Role.Owner : null,
                assignment.Role.TokenSecretName,
                // A token-only role's lanes read no key, so a key half an
                // earlier release recorded is not shown.
                keyed(assignment.Role) ? assignment.Role.KeySecretName : null,
                assignment.TokenSetOn,
                assignment.TokenSetAt,
                keyed(assignment.Role) ? assignment.KeySetOn : null,
                keyed(assignment.Role) ? assignment.KeySetAt : null))],
            entry.ConsoleApiKeySetOn,
            entry.AdminKeySetOn,
            entry.BacksCiRole,
            entry.CostSettingsConfirmedOn,
            entry.CiTokenStoredOn,
            entry.ApiCreditResetDay,
            entry.ApiCreditExhaustedAt,
            resetsAt is not null,
            resetsAt);
    }

    public async Task<DashboardView> AssembleAsync(CancellationToken cancellationToken)
    {
        try
        {
            _ = await executor.RepairStaleIdentityAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (!CliLogoutMonitor.IsTokenAbsence(exception))
            {
                WarnUnreadableOnce(options.LiveConfigDirectory, exception.Message, live: true);
            }
        }

        OAuthAccountBlock? liveAccount = await stateFile.ReadAccountBlockAsync(cancellationToken);
        (CredentialPair? livePair, bool liveUnreadable) = await ReadLivePairAsync(cancellationToken);
        IReadOnlyList<ParkedProfile> parked = await profiles.ListAsync(cancellationToken);
        StatuslineSnapshot? snapshot = await tee.ReadAsync(cancellationToken);
        Roster roster = await rosterFile.ReadAsync(cancellationToken);
        AccountEmail? liveEmail = liveAccount?.Email;
        DateTimeOffset capturedAt = timeProvider.GetUtcNow();
        string? cliLoggedOutSentence = cliLogout.Sentence(capturedAt);
        bool cliLoggedOut = cliLoggedOutSentence is not null;
        IReadOnlyList<WslSideState> sides = await coordinator.ReadSidesAsync(cancellationToken);

        WindowsHold hold = await WindowsHoldResolver.ResolveAsync(liveAccount, livePair?.Fingerprint, profiles, _liveOwner, cancellationToken, slots.LocalMachine);
        FleetDashboardSnapshot fleet = ReadFleetDashboardSnapshot();
        string FormatSessionHolder(HolderRecord record) => FormatHolderDisplayLabel(record, fleet);

        List<string> warnings = [];
        List<(AccountCardView Card, AccountStanding Standing, bool HasUsableParkedFamily)> built = [];
        DashboardSnapshot published = state.Read();
        ObserveSides(sides, published);
        if (liveEmail is AccountEmail live)
        {
            ParkedProfile? ownFolder = parked.FirstOrDefault(profile => profile.Email == live);
            string liveFolder = ownFolder?.FolderPath ?? profiles.FolderPathFor(live);
            (UsageSnapshot? observed, string? note) = Attribute(snapshot, live, published.PreSwitchWindows);
            if (observed is not null)
            {
                quota.RecordObservation(observed);
            }

            CardSessionSummary sessionInfo = await _sessionFamilyAssembler.ReadAsync(
                live, liveFolder, hold, sides, roster.Find(live), capturedAt, cliLoggedOut, warnings, cancellationToken, FormatSessionHolder);
            built.Add(Card(
                live,
                isLive: true,
                livePair is not null || liveUnreadable,
                ownFolder?.FolderPath,
                observed,
                note,
                roster,
                capturedAt,
                livePair?.LoginExpiresAt,
                liveAccount?.ProfileFetchedAt,
                sessionInfo,
                sides,
                fleet,
                cliLoggedOut,
                cliLoggedOutSentence));
        }

        foreach (ParkedProfile profile in parked.Where(candidate => candidate.Email != liveEmail))
        {
            CredentialPair? parkedPair = await ReadParkedPairAsync(profile, cancellationToken);
            CardSessionSummary sessionInfo = await _sessionFamilyAssembler.ReadAsync(
                profile.Email, profile.FolderPath, hold, sides, roster.Find(profile.Email), capturedAt, cliLoggedOut, warnings, cancellationToken, FormatSessionHolder);
            CredentialPair? effectivePair = sessionInfo.UsableParkedPair ?? parkedPair;
            bool loginRejected = quota.IsLoginRejected(profile.Email, effectivePair?.Fingerprint);
            built.Add(Card(
                profile.Email,
                isLive: false,
                profile.HasCredentials || sessionInfo.ParkedSessionCount > 0,
                profile.FolderPath,
                observed: null,
                note: null,
                roster,
                capturedAt,
                effectivePair?.LoginExpiresAt,
                profile.Account?.ProfileFetchedAt,
                sessionInfo,
                sides,
                fleet,
                cliLoggedOut,
                loginDead: loginRejected,
                loginPaused: !loginRejected && quota.IsLoginDead(profile.Email, effectivePair?.Fingerprint, capturedAt)));
        }

        foreach (AccountEmail email in roster.Entries
            .Where(entry => !built.Exists(pair => string.Equals(pair.Card.Email, entry.Email.Value, StringComparison.Ordinal)))
            .Select(static entry => entry.Email))
        {
            string folder = profiles.FolderPathFor(email);
            CardSessionSummary sessionInfo = await _sessionFamilyAssembler.ReadAsync(
                email, folder, hold, sides, roster.Find(email), capturedAt, cliLoggedOut, warnings, cancellationToken, FormatSessionHolder);
            built.Add(Card(
                email, isLive: false, hasCredentials: sessionInfo.ParkedSessionCount > 0, folder, observed: null, note: null, roster, capturedAt,
                loginExpiresAt: sessionInfo.UsableParkedPair?.LoginExpiresAt,
                loggedInAt: null,
                sessionInfo: sessionInfo,
                sides,
                fleet,
                cliLoggedOut));
        }

        var byStanding = built.ToDictionary(
            static pair => pair.Standing,
            static pair => (pair.Card, pair.HasUsableParkedFamily),
            (IEqualityComparer<AccountStanding>)ReferenceEqualityComparer.Instance);
        List<AccountCardView> cards = [.. AccountAvailability
            .Arrange([.. built.Select(static pair => pair.Standing)], capturedAt)
            .Select(arranged => EnrichCardWithFleet(
                byStanding[arranged.Standing].Card with
                {
                    Standing = Wire(arranged.Key.Standing),
                    NextResetAt = arranged.Key.NextResetAt,
                    LimitedModel = arranged.Key.LimitedModel,
                },
                arranged.Standing.Email,
                sides,
                fleet,
                cliLoggedOut,
                slots.Enabled,
                byStanding[arranged.Standing].HasUsableParkedFamily))];

        if (liveEmail is null && livePair is not null)
        {
            warnings.Add("The live directory holds a credential pair but the state file names no account.");
        }

        if (liveEmail is null && cliLoggedOutSentence is not null)
        {
            warnings.Add(cliLoggedOutSentence);
        }

        if (published.LastReconciliation is { SwitchingBlocked: true } blocked)
        {
            warnings.Add(blocked.JournalOutcome);
        }

        if (published.HandOffBanner is string inTransit)
        {
            warnings.Add(inTransit);
        }

        warnings.AddRange(QuarantinedFamilies());

        warnings.AddRange(quota.RecoveryWarnings());

        ApiKeyAutoRotationView? autoRotationView = null;
        if (apiKeyAutoRotation is not null)
        {
            ApiKeyAutoRotationSnapshot autoState = apiKeyAutoRotation.State;
            List<string> disabledOrgs = [.. autoState.DisabledOrganizations.Order(StringComparer.OrdinalIgnoreCase)];
            if (disabledOrgs.Count > 0)
            {
                DateTimeOffset? soonestReset = roster.Entries
                    .Select(entry => ApiCreditPool.NextResetIfExhausted(entry, capturedAt))
                    .Where(static reset => reset is not null)
                    .Min();
                string resetPhrase = soonestReset is DateTimeOffset next
                    ? $" Next credit reset: {next.UtcDateTime:yyyy-MM-dd HH:mm} UTC."
                    : string.Empty;
                ConfigurationSwitchDefinition costGate = ConfigurationSwitchCatalog.Default.CostGate;
                warnings.Add($"All eligible promo API keys are exhausted; {costGate.Name}={costGate.StoppedValueText} set in {string.Join(", ", disabledOrgs)}.{resetPhrase}");
            }

            autoRotationView = new ApiKeyAutoRotationView(
                apiKeyAutoRotation.IsEnabled,
                (int)apiKeyAutoRotation.PollInterval.TotalMinutes,
                apiKeyAutoRotation.InProgress,
                disabledOrgs,
                autoState.LastCheckedAt,
                autoState.LastSummary,
                autoState.LastError);
        }

        UsageAlertSnapshot? alerts = quota.Alerts;

        IReadOnlyList<UsageLimit> Limits(AccountEmail email) =>
            quota.MergedFor(email)?.Rows.Select(static row => row.Limit).ToList() ?? [];

        List<FleetHolder> activeFleetHolders = CollectActiveFleetHolders(cards, fleet);

        return new DashboardView(
            new LiveAccountView(liveEmail?.Value, livePair is not null, livePair?.Fingerprint.Sha256Hex[..12]),
            cards,
            published.LastReconciliation?.Banner,
            await SetupSentenceAsync(cards, liveAccount, cancellationToken),
            warnings,
            capturedAt,
            Pass(capturedAt, cards),
            [.. (alerts?.Alerts ?? []).Select(alert => new AlertView(
                alert.Account.Value,
                Wire(alert.Level),
                alert.Percent,
                alert.Threshold,
                alert.Window,
                UsageAlerts.BestSpare(roster, alert.Account, Limits, capturedAt, activeFleetHolders)?.Value))],
            alerts?.ComputedAt,
            UsageAlerts.For(LimitKind.WeeklyAll).Ascending,
            TokenOnlyPrefixes(laneCatalog.Snapshot.Catalog),
            LaneCatalogView.Of(laneCatalog),
            autoRotationView,
            fleet.LocalMachineLabel,
            AppComposition.Version,
            fleet.LocalMachineId,
            fleet.SyncPaused,
            fleet.RemotePeers,
            LocalSide: PeerV2ImportHandler.LocalSideName.Value,
            CiLaneAttribution: ciLaneAttribution?.GetSummary(TimeSpan.FromDays(7), capturedAt));
    }

    /// <summary>The prefixes the page treats as token-only: the catalog's unkeyed roles once it is read, else the fixed list.</summary>
    private static IReadOnlyList<string> TokenOnlyPrefixes(LaneCatalog? catalog) => catalog is null
        ? CiRole.TokenOnlyPrefixes
        : [.. catalog.Roles
            .Where(role => catalog.IsKeyed(new CiRole(role.Prefix, CiSecretScope.Organization, catalog.Organization)) == false)
            .Select(static role => role.Prefix)];

    /// <summary>
    /// The first-run sentence, or null once the roster holds an account the
    /// operator can use: one that is not paused and is either live or already
    /// has credentials. Adopt, then Login, then Add, in that order, because
    /// the machine is usually already logged in and Adopt is the step that
    /// ends that. A live seat adopt-live would refuse as not Max is not
    /// offered Adopt; the sentence falls through to Login or to Add.
    /// </summary>
    private async Task<string?> SetupSentenceAsync(
        List<AccountCardView> cards,
        OAuthAccountBlock? liveAccount,
        CancellationToken cancellationToken)
    {
        if (cards.Exists(static card => card.Roster is { Paused: false } && (card.IsLive || card.HasCredentials || card.CanSwitchHere)))
        {
            return null;
        }

        if (liveAccount is OAuthAccountBlock liveBlock
            && liveBlock.Email is AccountEmail live
            && cards.Exists(static card => card.IsLive && card.Roster is null)
            && !await LiveSeatRefusedAsync(liveBlock, live, cancellationToken))
        {
            return AdoptSentence;
        }

        if (cards.Exists(static card => card.Roster is not null && !card.IsLive && !card.HeldAway && !card.HasCredentials))
        {
            return LoginSentence;
        }

        return AddSentence;
    }

    /// <summary>
    /// Whether adopt-live would answer 409 for this live seat. The account
    /// block can admit a Max tier and can never refuse one, which is the
    /// admission rule the adopt route already uses, so the CLI is asked only
    /// when the block does not already admit. A Max or refused judgment is
    /// remembered for that e-mail and that <c>organizationRateLimitTier</c>,
    /// and only for <see cref="LiveSeatJudgmentLifetime"/>. An unknown read
    /// is not remembered.
    /// </summary>
    private async Task<bool> LiveSeatRefusedAsync(
        OAuthAccountBlock liveAccount,
        AccountEmail live,
        CancellationToken cancellationToken)
    {
        if (_tierPolicy.Evaluate(null, liveAccount).Verdict == SubscriptionTierVerdict.Admitted)
        {
            return false;
        }

        LiveSeatJudgment? judged = _liveSeatJudgment;
        if (judged is not null && JudgmentStillApplies(judged, live, liveAccount))
        {
            return judged.Refused;
        }

        Result<ClaudeAuthStatus, string> status = await authStatus.ReadAsync(options.LiveConfigDirectory, cancellationToken);
        SubscriptionTierVerdict verdict = _tierPolicy.Evaluate(status.IsSuccess ? status.Value : null, liveAccount).Verdict;
        if (verdict == SubscriptionTierVerdict.Unknown)
        {
            return false;
        }

        bool refused = verdict == SubscriptionTierVerdict.Refused;
        _liveSeatJudgment = new LiveSeatJudgment(live.Value, liveAccount.OrganizationRateLimitTier, refused, timeProvider.GetUtcNow());
        return refused;
    }

    private bool JudgmentStillApplies(LiveSeatJudgment judged, AccountEmail live, OAuthAccountBlock liveAccount) =>
        string.Equals(judged.Email, live.Value, StringComparison.Ordinal)
        && string.Equals(judged.RateLimitTier, liveAccount.OrganizationRateLimitTier, StringComparison.Ordinal)
        && timeProvider.GetUtcNow() - judged.ReadAt < LiveSeatJudgmentLifetime;

    /// <summary>One live e-mail, the tier string it was read against, and when.</summary>
    private sealed record LiveSeatJudgment(string Email, string? RateLimitTier, bool Refused, DateTimeOffset ReadAt);

    /// <summary>
    /// One card, whichever of the three sources it came from, beside the standing
    /// the ordering keys on. Both come out of one merge, called once here: a
    /// second call would let the rows the operator reads and the figures the
    /// order was computed from drift apart on the live card, which is exactly the
    /// disagreement the merged snapshot exists to make impossible.
    /// </summary>
    private (AccountCardView Card, AccountStanding Standing, bool HasUsableParkedFamily) Card(
        AccountEmail email,
        bool isLive,
        bool hasCredentials,
        string? folder,
        UsageSnapshot? observed,
        string? note,
        Roster roster,
        DateTimeOffset capturedAt,
        DateTimeOffset? loginExpiresAt,
        DateTimeOffset? loggedInAt,
        CardSessionSummary sessionInfo,
        IReadOnlyList<WslSideState> sides,
        FleetDashboardSnapshot fleet,
        bool cliLoggedOut = false,
        string? cliLoggedOutSentence = null,
        bool loginDead = false,
        bool loginPaused = false)
    {
        SlotSnapshot? slot = sessionInfo.PrimarySlot;
        WslSideState? holder = Holder(slot, sides, fleet);
        bool heldAway = sessionInfo.AnyFamilyHeldElsewhere;
        MergedUsage? merged = quota.MergedFor(email, observed);

        if (slot?.State == SlotState.HeldElsewhere && !isLive)
        {
            string side = Named(slot, holder, fleet);
            note = "in use by " + side + "; figures come from " + side + " sessions and from Refresh";
            loginExpiresAt = holder is { Online: true } && holder.LiveAccount == email
                ? holder.LoginExpiresAt
                : null;
        }

        string? liveOn = isLive ? null : sides.FirstOrDefault(side => side.Online && side.LiveAccount == email)?.Side.Value;
        RosterEntry? entry = roster.Find(email);
        RefreshStateView refresh = ApplyRemoteHolderRefreshNote(
            Refresh(email, folder),
            sessionInfo.HeldElsewhereRecord ?? slot?.Record,
            fleet);
        bool stranded = refresh.State == Kebab(RefreshOutcomeKind.Stranded);
        if (!stranded)
        {
            if (liveOn is not null && loginDead)
            {
                refresh = refresh with { Message = RefreshMessages.LoginDeadLiveOn(liveOn) };
            }
            else if (liveOn is not null && loginPaused)
            {
                refresh = refresh with { Message = RefreshMessages.LoginPausedLiveOn(liveOn) };
            }
            else if (loginPaused)
            {
                refresh = new RefreshStateView(
                    Kebab(RefreshOutcomeKind.LoginDead),
                    entry is { Paused: true } ? RefreshMessages.LoginPausedOnRoster : RefreshMessages.LoginPresumedDead,
                    RetryAt: null);
            }
        }

        bool hasUsableParkedFamily = !cliLoggedOut && sessionInfo.HasUsableParkedFamily;
        string? loggedOutOn = slot?.State == SlotState.HeldElsewhere && holder is { Online: true, LiveLoginDead: true } && holder.LiveAccount == email
            ? holder.Side.Value
            : null;
        IReadOnlyList<AccountEmail> sharedProfileWith = roster.SharedBrowserProfileWith(email);
        string? browserProfileWarning = sharedProfileWith.Count > 0
            ? "Shares browser profile with " + string.Join(", ", sharedProfileWith.Select(static other => other.Value)) + "; change one in Edit roster settings and notes."
            : null;
        string? cliLoggedOutText;
        if (isLive)
        {
            cliLoggedOutText = cliLoggedOutSentence;
        }
        else
        {
            cliLoggedOutText = loggedOutOn is null
                ? null
                : "The CLI on " + loggedOutOn + " logged out of this account; log in again.";
        }

        return (
            new AccountCardView(
                email.Value,
                isLive,
                hasCredentials,
                folder,
                Usage(merged, capturedAt),
                note,
                refresh,
                View(entry, laneCatalog.IsKeyedNow, capturedAt),
                LoginExpiresAt: loginExpiresAt,
                LoggedInAt: loggedInAt,
                LoginDead: loginDead && !stranded,
                LoginPaused: loginPaused && !stranded,
                LiveOn: liveOn,
                Slot: Word(slot),
                Chip: Chip(slot, holder, fleet),
                CanSwitchHere: !isLive && hasUsableParkedFamily,
                HeldAway: heldAway,
                OfferedTo: [.. sides
                    .Where(side => slots.Enabled && side.Online && hasUsableParkedFamily && side.LiveAccount != email)
                    .Select(static side => side.Side.Value)],
                CliLoggedOut: cliLoggedOutText,
                LoggedOutOn: loggedOutOn,
                BrowserProfileWarning: browserProfileWarning,
                SessionFamilyCount: sessionInfo.SessionFamilyCount,
                ParkedSessionCount: sessionInfo.ParkedSessionCount,
                ActiveHolders: sessionInfo.ActiveHolders,
                IsMultiActive: sessionInfo.IsMultiActive,
                SessionFamilies: sessionInfo.SessionFamilies),
            new AccountStanding(email, isLive, entry?.Paused ?? false, hasCredentials, merged?.Merged, loginExpiresAt, HeldElsewhere: heldAway && !hasUsableParkedFamily),
            hasUsableParkedFamily);
    }

    /// <summary>One account's slot as the plain word the wire has carried since the store was shared.</summary>
    private static string? Word(SlotSnapshot? slot) => slot?.State switch
    {
        null => null,
        SlotState.Parked => "parked",
        SlotState.HeldHere => "held-here",
        SlotState.HeldElsewhere => "held-elsewhere",
        SlotState.InTransit => "in-transit",
        _ => "never-logged-in",
    };

    /// <summary>
    /// The login expiry inside one parked folder's credential file, or null when
    /// the folder holds no file or the file cannot be read.
    /// <para>
    /// Any failure to read or parse the file, whatever its shape, costs the card
    /// one blank line and the log one warning, never the page: a missing key, a
    /// value of the wrong type, an epoch outside the range an instant can hold, a
    /// torn write, a permission error, or whatever the next writer into a profile
    /// folder invents. The kinds are not listed in the filter, because the list is
    /// what would go stale; only cancellation is let through.
    /// </para>
    /// <para>
    /// The folder's own leaf reaches the log beside the store's reason. The reason
    /// can name the file path, since it is the store's own exception message, and a
    /// framework exception can quote the argument it rejected, so it can name a
    /// number the file holds, but never a secret the file holds. The first warning
    /// is the one that is kept: a folder that stays unreadable does not log again
    /// on every poll.
    /// </para>
    /// </summary>
    private async Task<CredentialPair?> ReadParkedPairAsync(ParkedProfile profile, CancellationToken cancellationToken)
    {
        if (!profile.HasCredentials)
        {
            return null;
        }

        try
        {
            CredentialPair? pair = await pairs.ReadParkedAsync(profile.FolderPath, cancellationToken);
            ForgetUnreadable(profile.FolderPath);
            return pair;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            WarnUnreadableOnce(profile.FolderPath, exception.Message, live: false);
            return null;
        }
    }

    /// <summary>
    /// The live pair, or an unreadable flag when the file is there and cannot
    /// be parsed. Absence is a null pair and a clear flag: the card then says
    /// the account needs a login. A torn file keeps the card and drops the
    /// expiry, which is the same degradation a parked folder already has. A
    /// file that lacks tokens is neither of those: the logout monitor already
    /// recorded it, and the exception is not logged because it names the path.
    /// </summary>
    private async Task<(CredentialPair? Pair, bool Unreadable)> ReadLivePairAsync(CancellationToken cancellationToken)
    {
        try
        {
            CredentialPair? pair = await pairs.ReadLiveAsync(cancellationToken);
            ForgetUnreadable(options.LiveConfigDirectory);
            return (pair, false);
        }
        catch (InvalidDataException exception) when (CliLogoutMonitor.IsTokenAbsence(exception))
        {
            return (null, false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            WarnUnreadableOnce(options.LiveConfigDirectory, exception.Message, live: true);
            return (null, true);
        }
    }

    private void WarnUnreadableOnce(string folderPath, string reason, bool live)
    {
        lock (_unreadableWarningGate)
        {
            if (!_unreadableFoldersWarned.Add(folderPath))
            {
                return;
            }
        }

        if (live)
        {
            LogLiveCredentialsUnreadable(reason);
            return;
        }

        LogLoginExpiryUnreadable(FolderName(folderPath), reason);
    }

    private void ForgetUnreadable(string folderPath)
    {
        lock (_unreadableWarningGate)
        {
            _unreadableFoldersWarned.Remove(folderPath);
        }
    }

    /// <summary>
    /// One line per superseded family the store took in and may not use, read
    /// off the quarantine directory itself rather than from anything held in
    /// memory. That is what makes it survive a restart and outlive the switch
    /// that put the file there: nothing clears this line but the operator
    /// deciding what to do with the file it names.
    /// </summary>
    private IEnumerable<string> QuarantinedFamilies()
    {
        string root = options.SupersededQuarantineDirectory;
        if (!Directory.Exists(root))
        {
            return [];
        }

        return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(static path => Path.GetFileName(Path.GetDirectoryName(path) ?? string.Empty).EndsWith(WslSwitch.DeadLoginSuffix, StringComparison.Ordinal)
                ? "A parked login the token endpoint rejected was quarantined at " + path
                    + " when a new login of that account was parked in its place. It is never used here; delete it under Old credentials once the new login works."
                : "A superseded token family is quarantined at " + path
                    + ". It is never used and never deleted on its own; delete it under Old credentials once that account has been logged out on the side that held it.");
    }

    private static string FolderName(string folderPath) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath)));

    [LoggerMessage(Level = LogLevel.Warning, Message = "login expiry unreadable for {Folder}: {Reason}")]
    private partial void LogLoginExpiryUnreadable(string folder, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "live credentials unreadable: {Reason}")]
    private partial void LogLiveCredentialsUnreadable(string reason);

    /// <summary>
    /// The merged numbers as the card shows them: the five-hour and seven-day
    /// rows first, then every scoped row, then anything the endpoint has added
    /// since this build shipped.
    /// <para>
    /// The merge itself belongs to the Core rule that the ordering also keys on,
    /// so nothing about which figure wins is decided here. What is decided here
    /// is what the page owes a reader: a bucket no source carries is still
    /// emitted, unknown, so the card admits what it does not know instead of
    /// showing a shorter list, and the rows come out in the order the page lists
    /// them rather than the order the sources happened to arrive in.
    /// </para>
    /// <para>
    /// A row whose window has reset since it was captured loses its percentage,
    /// because a figure from the window before this one measures nothing the
    /// operator can act on.
    /// </para>
    /// </summary>
    internal static UsageView Usage(MergedUsage? merged, DateTimeOffset capturedAt)
    {
        if (merged is null)
        {
            return UsageView.Unread;
        }

        List<(UsageSnapshot? Source, UsageLimit Limit)> rows = [.. merged.Rows.Select(static row => ((UsageSnapshot?)row.Source, row.Limit))];
        foreach (UsageLimit bucket in UsageBuckets.Always.Where(bucket => !rows.Exists(row => row.Limit.Kind == bucket.Kind)))
        {
            rows.Add((null, bucket));
        }

        UsageSnapshot? sessionless = merged.SessionlessRead;

        return new UsageView(
            Wire(merged.Card.Source),
            merged.Card.CapturedAt,
            [.. rows.OrderBy(row => Position(row.Limit.Kind)).Select(row => row.Source is null && row.Limit.Kind == LimitKind.Session && sessionless is not null
                ? NotApplicable(row.Limit, sessionless, merged.Card)
                : Row(row.Source, row.Limit, merged.Card, capturedAt))],
            Credits(merged.Merged.ExtraUsage));
    }

    private static UsageLimitView Row(UsageSnapshot? source, UsageLimit limit, UsageSnapshot card, DateTimeOffset capturedAt)
    {
        if (source is null)
        {
            return UsageLimitView.Unknown(limit);
        }

        bool reset = limit.HasResetBy(capturedAt);
        bool own = ReferenceEquals(source, card);
        return new UsageLimitView(
            limit.RawKind,
            limit.Label,
            reset ? null : limit.Percent,
            limit.ResetsAt,
            limit.Severity,
            own ? null : Wire(source.Source),
            own ? null : source.CapturedAt,
            Known: true,
            WindowReset: reset);
    }

    /// <summary>
    /// A bucket the account's plan does not have, dated by the full read that
    /// listed no such window, so the page can tell how current that is.
    /// </summary>
    private static UsageLimitView NotApplicable(UsageLimit bucket, UsageSnapshot read, UsageSnapshot card)
    {
        bool own = ReferenceEquals(read, card);
        return UsageLimitView.Unknown(bucket) with
        {
            Source = own ? null : Wire(read.Source),
            CapturedAt = own ? null : read.CapturedAt,
            NotApplicable = true,
        };
    }

    private static UsageCreditsView? Credits(ExtraUsageState? credits) => credits is null
        ? null
        : new UsageCreditsView(credits.IsEnabled, credits.DisabledReason, credits.SpendLimitReached);

    /// <summary>The order the page lists the buckets in; ties keep the order the sources gave them.</summary>
    private static int Position(LimitKind kind) => kind switch
    {
        LimitKind.Session => 0,
        LimitKind.WeeklyAll => 1,
        LimitKind.WeeklyScoped => 2,
        _ => 3,
    };

    /// <summary>An alert's level as the page spells it.</summary>
    private static string Wire(AlertLevel level) => level switch
    {
        AlertLevel.Warning => "warning",
        AlertLevel.Critical => "critical",
        _ => throw new ArgumentOutOfRangeException(nameof(level)),
    };

    /// <summary>A source as the page spells it. No JSON enum converter is configured, so every enum crosses the wire as a word.</summary>
    private static string Wire(QuotaSource source) => source switch
    {
        QuotaSource.StatuslineSnapshot => "snapshot",
        QuotaSource.OnDemandRefresh => "refresh",
        _ => "cached",
    };

    /// <summary>
    /// Where an account stands, as the page spells it. The word a card cannot
    /// derive for itself: a page holding only an instant cannot tell an account
    /// that is free now from one nobody has read.
    /// <para>
    /// Every member is named and the default throws, because a member added later
    /// would otherwise reach the page as "no usage read yet": the one word that
    /// tells the operator nothing is known about an account, said about an account
    /// this code simply has no word for yet.
    /// </para>
    /// </summary>
    private static string Wire(AvailabilityStanding standing) => standing switch
    {
        AvailabilityStanding.Usable => "usable",
        AvailabilityStanding.ModelLimited => "model-limited",
        AvailabilityStanding.Limited => "limited",
        AvailabilityStanding.Exhausted => "exhausted",
        AvailabilityStanding.Unread => "unread",
        AvailabilityStanding.Paused => "paused",
        _ => throw new ArgumentOutOfRangeException(nameof(standing)),
    };

    /// <summary>
    /// One card's refresh state. A folder holding a recovery file is stranded
    /// whatever the last outcome said: the strand outlives the pass that caused
    /// it and is what the page disables Switch on, so a later budget refusal must
    /// not paper over it.
    /// </summary>
    private RefreshStateView Refresh(AccountEmail email, string? folder)
    {
        if (folder is string stranded && recovery.HasRecoveryFor(stranded))
        {
            return new RefreshStateView(
                Kebab(RefreshOutcomeKind.Stranded),
                RefreshMessages.Stranded,
                RetryAt: null,
                FailureReason: RefreshFailureReasons.ToWireCode(RefreshFailureReason.Stranded),
                RecordedAt: quota.OutcomeFor(email)?.RecordedAt,
                RecoveryHint: RefreshMessages.RecoveryHintFor(RefreshFailureReason.Stranded));
        }

        return Refresh(quota.OutcomeFor(email));
    }

    /// <summary>An account's last outcome as the wire reads it, or idle before it has one.</summary>
    internal static RefreshStateView Refresh(RefreshOutcome? outcome) => outcome is null
        ? RefreshStateView.Idle
        : new RefreshStateView(
            Kebab(outcome.Kind),
            outcome.Message,
            outcome.RetryAt,
            FailureReason: RefreshFailureReasons.ToWireCode(outcome.EffectiveFailureReason),
            RecordedAt: outcome.RecordedAt,
            RecoveryHint: outcome.EffectiveRecoveryHint);

    /// <summary>
    /// An outcome kind as the wire spells it: <c>SessionWillRefresh</c> becomes
    /// <c>session-will-refresh</c>. Derived rather than listed in a switch, so a
    /// kind added later cannot reach the page under a name nobody updated.
    /// </summary>
    private static string Kebab(RefreshOutcomeKind kind)
    {
        string name = kind.ToString();
        StringBuilder kebab = new(name.Length + 4);
        foreach (char letter in name)
        {
            if (char.IsUpper(letter) && kebab.Length > 0)
            {
                _ = kebab.Append('-');
            }

            _ = kebab.Append(char.ToLowerInvariant(letter));
        }

        return kebab.ToString();
    }

    /// <summary>
    /// Keeps every other side's tee observation under the account it names, so
    /// the card for that account still has it after the side moves on. The
    /// same pre-switch rule as <see cref="Attribute"/>: a tee still carrying
    /// the windows that side's tee held when the leader switched it belongs to
    /// the account that left, whatever name it carries, and is not kept. The
    /// marker is cleared by the first observation of the incoming account whose
    /// windows differ.
    /// </summary>
    private void ObserveSides(IReadOnlyList<WslSideState> sides, DashboardSnapshot published)
    {
        foreach (WslSideState side in sides)
        {
            if (side.Usage is not StatuslineSnapshot sideTee || sideTee.Account is not AccountEmail named)
            {
                continue;
            }

            if (published.SidePreSwitchWindows?.GetValueOrDefault(side.Side) is PreSwitchWindows before)
            {
                if (before.StillCarriedBy(sideTee))
                {
                    continue;
                }

                if (named == side.LiveAccount)
                {
                    state.Publish(current => current.WithoutObservedSidePreSwitchWindows(side.Side, before));
                }
            }

            quota.RecordObservation(UsageSnapshot.FromStatusline(sideTee, named));
        }
    }

    /// <summary>
    /// Decides whether the tee's observation belongs to <paramref name="account"/>.
    /// The tee file is last-writer-wins across every session on the machine, so a
    /// snapshot is only ever shown on the card it names, and there are four ways
    /// it names nothing usable:
    /// <list type="number">
    /// <item>no snapshot at all (the file is absent, unreadable, or carries no
    /// <c>rate_limits</c>): the card simply has no numbers;</item>
    /// <item>the snapshot carries no <c>account.email</c>, because the writer
    /// predates that field or could not attribute the observation;</item>
    /// <item>the snapshot names another account;</item>
    /// <item>the snapshot names this account but still carries the windows the
    /// outgoing account left behind, which is what a session mid-turn at switch
    /// time writes.</item>
    /// </list>
    /// </summary>
    private (UsageSnapshot? Observed, string? Note) Attribute(
        StatuslineSnapshot? snapshot,
        AccountEmail account,
        PreSwitchWindows? preSwitchWindows)
    {
        if (snapshot is null)
        {
            return (null, null);
        }

        if (snapshot.Account is not AccountEmail observed)
        {
            return (null, "The statusline snapshot names no account, so it is not shown here.");
        }

        if (observed != account)
        {
            return (null, "The statusline snapshot names " + observed.Value + ", not this account.");
        }

        if (preSwitchWindows is PreSwitchWindows before)
        {
            if (before.StillCarriedBy(snapshot))
            {
                return (null, "Pre-switch windows: this snapshot still carries the outgoing account's reset times.");
            }

            state.Publish(current => current.WithoutObservedPreSwitchWindows(before));
        }

        return (UsageSnapshot.FromStatusline(snapshot, account), null);
    }
}
