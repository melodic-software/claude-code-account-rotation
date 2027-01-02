using System.Text;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Routing;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Dashboard;

internal sealed partial class DashboardAssembler
{
    private readonly ICredentialPairStore _pairs;
    private readonly ClaudeStateFile _stateFile;
    private readonly ProfileFolderStore _profiles;
    private readonly SharedStoreSlots _slots;
    private readonly QuotaState _quota;
    private readonly SwitchOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly CliLogoutMonitor? _cliLogout;
    private readonly RosterFile _rosterFile;
    private readonly RateLimitsTeeFileReader _tee;
    private readonly DashboardState _state;
    private readonly LaneCatalogStore _laneCatalog;
    private readonly ApiKeyAutoRotator? _apiKeyAutoRotation;
    private readonly CiLaneAttributionStore? _ciLaneAttribution;
    private readonly LiveDirectorySwitch _executor;
    private readonly WslSwitch _coordinator;
    private readonly IClaudeCliAuthStatus _authStatus;
    private readonly SubscriptionTierPolicy _tierPolicy;
    private readonly DashboardFleet _fleet;
    private readonly LiveOwnerRecord _liveOwner;
    private readonly DashboardCardBuilder _cards;
    private readonly ILogger<DashboardAssembler> _logger;
    private LiveSeatJudgment? _liveSeatJudgment;

    private readonly Lock _unreadableWarningGate = new();

    private readonly HashSet<string> _unreadableFoldersWarned = [with(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)];

    private const string AdoptSentence = "Click Adopt to put the live account on the roster.";

    private const string LoginSentence = "Click Log in on the account that needs a login.";

    private const string AddSentence = "Use Add an account, then Login.";

    internal static readonly TimeSpan LiveSeatJudgmentLifetime = TimeSpan.FromMinutes(1);

    public DashboardAssembler(
        AccountFiles files,
        SwitchGuards guards,
        DashboardFigures figures,
        DashboardSwitches switches,
        ILogger<DashboardAssembler> logger)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(guards);
        ArgumentNullException.ThrowIfNull(figures);
        ArgumentNullException.ThrowIfNull(switches);
        ArgumentNullException.ThrowIfNull(logger);
        _pairs = files.Pairs;
        _stateFile = files.StateFile;
        _profiles = files.Profiles;
        _slots = files.Slots;
        _quota = guards.Quota;
        _options = guards.Options;
        _timeProvider = guards.Clock;
        _cliLogout = guards.CliLogout;
        _rosterFile = figures.RosterFile;
        _tee = figures.Tee;
        _state = figures.State;
        _laneCatalog = figures.LaneCatalog;
        _apiKeyAutoRotation = figures.ApiKeyAutoRotation;
        _ciLaneAttribution = figures.CiLaneAttribution;
        _executor = switches.Windows;
        _coordinator = switches.Wsl;
        _authStatus = switches.AuthStatus;
        _tierPolicy = switches.TierPolicy ?? SubscriptionTierPolicy.Default;
        _fleet = figures.Fleet;
        _liveOwner = new LiveOwnerRecord(guards.Options.AppDataDirectory, guards.Clock, logger);
        _logger = logger;
        _cards = new DashboardCardBuilder(
            files,
            figures.LaneCatalog,
            guards.Quota,
            (folder, reason) => WarnUnreadableOnce(folder, reason, live: false),
            ForgetUnreadable);
    }

    public static RosterEntryView? View(RosterEntry? entry, Func<CiRole, bool> keyed, DateTimeOffset now)
    {
        if (entry is null)
        {
            return null;
        }

        DateTimeOffset? resetsAt = ApiCreditPool.NextResetIfExhausted(entry, now);
        return new RosterEntryView(
            entry.Email.Value,
            entry.Alias,
            entry.Browser?.ToString().ToLowerInvariant(),
            entry.BrowserProfileDirectory,
            entry.Paused,
            entry.Notes,
            entry.CiTokenGeneratedOn,
            SecretView(entry.CiTokenSecret),
            [.. entry.CiRoles.Select(assignment => RoleView(assignment, keyed(assignment.Role)))],
            entry.ConsoleApiKeySetOn,
            entry.AdminKeySetOn,
            entry.BacksCiRole,
            entry.CostSettingsConfirmedOn,
            entry.CiTokenStoredOn,
            entry.ApiCreditResetDay,
            entry.ApiCreditExhaustedAt,
            resetsAt is not null,
            resetsAt,
            entry.AcknowledgeSharedBrowserProfile,
            SubscriptionStatuses.ToWire(entry.SubscriptionStatus));
    }

    private static CiTokenSecretView? SecretView(CiTokenSecret? secret) => secret?.Scope switch
    {
        null => null,
        CiSecretScope.Repository => new CiTokenSecretView(secret.Name, secret.Owner, null),
        CiSecretScope.Organization => new CiTokenSecretView(secret.Name, null, secret.Owner),
        _ => new CiTokenSecretView(secret.Name, null, null),
    };

    private static CiRoleView RoleView(CiRoleAssignment assignment, bool keyed) => new(
        assignment.Role.Name,
        assignment.Role.Prefix,
        assignment.Role.Scope == CiSecretScope.Repository ? assignment.Role.Owner : null,
        assignment.Role.Scope == CiSecretScope.Organization ? assignment.Role.Owner : null,
        assignment.Role.TokenSecretName,
        keyed ? assignment.Role.KeySecretName : null,
        assignment.TokenSetOn,
        assignment.TokenSetAt,
        keyed ? assignment.KeySetOn : null,
        keyed ? assignment.KeySetAt : null);

    public async Task<DashboardView> AssembleAsync(CancellationToken cancellationToken)
    {
        await RepairLiveNameAsync(cancellationToken);
        OAuthAccountBlock? liveAccount = await _stateFile.ReadAccountBlockAsync(cancellationToken);
        (CredentialPair? livePair, bool liveUnreadable) = await ReadLivePairAsync(cancellationToken);
        IReadOnlyList<ParkedProfile> parked = await _profiles.ListAsync(cancellationToken);
        StatuslineSnapshot? snapshot = await _tee.ReadAsync(cancellationToken);
        (RosterSnapshot rosterSnapshot, string? rosterProblem) = await _rosterFile.ReadWithProblemAsync(cancellationToken);
        Roster roster = rosterSnapshot.Roster;
        AccountEmail? liveEmail = liveAccount?.Email;
        DateTimeOffset capturedAt = _timeProvider.GetUtcNow();
        IReadOnlyList<WslSideState> sides = await _coordinator.ReadSidesAsync(cancellationToken);

        WindowsHold hold = await new WindowsHoldResolver(_profiles, _liveOwner, _slots.LocalMachine)
            .ResolveAsync(liveAccount, livePair?.Fingerprint, cancellationToken);
        FleetDashboardSnapshot fleet = DashboardFleetProjection.ReadFleetDashboardSnapshot(_fleet);

        List<string> warnings = rosterProblem is null ? [] : [rosterProblem];
        CardContext context = new(
            roster,
            sides,
            hold,
            capturedAt,
            _cliLogout?.Sentence(capturedAt),
            record => DashboardFleetProjection.FormatHolderDisplayLabel(record, fleet),
            warnings);
        DashboardSnapshot published = _state.Read();
        ObserveSides(sides, published);
        List<BuiltCard> built = [];
        if (liveEmail is AccountEmail live)
        {
            LiveSeat seat = new(live, liveAccount, livePair, liveUnreadable, Attribute(snapshot, live, published.PreSwitchWindows));
            built.Add(await _cards.LiveCardAsync(seat, parked, context, fleet, cancellationToken));
        }

        foreach (ParkedProfile profile in parked.Where(candidate => candidate.Email != liveEmail))
        {
            built.Add(await _cards.ParkedCardAsync(profile, context, fleet, cancellationToken));
        }

        foreach (AccountEmail email in roster.Entries
            .Where(entry => !built.Exists(card => string.Equals(card.Shown.Email, entry.Email.Value, StringComparison.Ordinal)))
            .Select(static entry => entry.Email))
        {
            built.Add(await _cards.FolderlessCardAsync(email, context, fleet, cancellationToken));
        }

        var spareRules = CiSpareRules.From(_fleet.RuntimeConfig?.CiAutomation ?? new CiAutomationOptions());
        (List<AccountCardView> cards, List<FleetHolder> activeFleetHolders, CiRecommendationsView ciRecommendations) =
            _cards.ArrangeCards(built, context, fleet, spareRules);
        if (liveEmail is null)
        {
            warnings.AddRange(NamelessSeatWarnings(livePair is not null, context.CliLoggedOutSentence));
        }

        warnings.AddRange(PublishedWarnings(published));
        warnings.AddRange(QuarantinedFamilies());
        warnings.AddRange(_quota.RecoveryWarnings());

        ApiKeyAutoRotationView? autoRotationView = AutoRotationView();
        if (autoRotationView is { DisabledOrganizations.Count: > 0 })
        {
            warnings.Add(ExhaustedKeysWarning(autoRotationView.DisabledOrganizations, roster, capturedAt));
        }

        RosterUsage usage = new(
            roster,
            _quota.MergedLimitsFor,
            capturedAt,
            _quota.DisqualifyingFailureFor);
        IReadOnlyList<UsageAlert> liveAlerts = UsageAlerts.Evaluate(usage);

        return new DashboardView(
            new LiveAccountView(liveEmail?.Value, livePair is not null, livePair?.Fingerprint.Sha256Hex[..12]),
            cards,
            published.LastReconciliation?.Banner,
            await SetupSentenceAsync(cards, liveAccount, cancellationToken),
            warnings,
            capturedAt,
            DashboardPassSummary.Build(_quota, capturedAt, cards),
            [.. liveAlerts.Select(alert => new AlertView(
                alert.Account.Value,
                Wire(alert.Level),
                alert.Percent,
                alert.Threshold,
                alert.Window,
                UsageAlerts.BestSpare(usage, alert.Account, activeFleetHolders, spareRules, requireStoredCiToken: true)?.Value))],
            capturedAt,
            UsageAlerts.For(LimitKind.WeeklyAll).Ascending,
            _laneCatalog.TokenOnlyPrefixes(_laneCatalog.Snapshot.Catalog),
            LaneCatalogView.Of(_laneCatalog),
            autoRotationView,
            fleet.LocalMachineLabel,
            AppVersion.Current,
            fleet.LocalMachineId,
            fleet.SyncPaused,
            fleet.RemotePeers,
            LocalSide: PeerV2ImportHandler.LocalSideName.Value,
            CiLaneAttribution: _ciLaneAttribution?.GetSummary(TimeSpan.FromDays(7), capturedAt),
            Sides: [.. sides.Select(side => new SideLineView(
                side.Side.Value,
                side.Online,
                side.LiveAccount?.Value,
                side.Detail,
                side.CanStart,
                side.VersionDrift,
                fleet.LocalMachineLabel,
                side.Version))],
            CiRecommendations: ciRecommendations);
    }

    internal static bool IsCooldownBudgetSkip(RefreshStateView refresh) =>
        DashboardPassSummary.IsCooldownBudgetSkip(refresh);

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

    internal static RefreshStateView Refresh(RefreshOutcome? outcome) => outcome is null
        ? RefreshStateView.Idle
        : new RefreshStateView(
            Kebab(outcome.Kind),
            outcome.Message,
            outcome.RetryAt,
            FailureReason: RefreshFailureReasons.ToWireCode(outcome.EffectiveFailureReason),
            RecordedAt: outcome.RecordedAt,
            RecoveryHint: outcome.EffectiveRecoveryHint);

    internal static string Wire(AvailabilityStanding standing) => standing switch
    {
        AvailabilityStanding.Usable => "usable",
        AvailabilityStanding.ModelLimited => "model-limited",
        AvailabilityStanding.Limited => "limited",
        AvailabilityStanding.Exhausted => "exhausted",
        AvailabilityStanding.Unread => "unread",
        AvailabilityStanding.Paused => "paused",
        _ => throw new ArgumentOutOfRangeException(nameof(standing)),
    };

    internal static string Kebab(RefreshOutcomeKind kind)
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

    private async Task RepairLiveNameAsync(CancellationToken cancellationToken)
    {
        try
        {
            _ = await _executor.RepairStaleIdentityAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (!CliLogoutMonitor.IsTokenAbsence(exception))
            {
                WarnUnreadableOnce(_options.LiveConfigDirectory, exception.Message, live: true);
            }
        }
    }

    private static IEnumerable<string> NamelessSeatWarnings(bool holdsPair, string? cliLoggedOutSentence)
    {
        if (holdsPair)
        {
            yield return "The live directory holds a credential pair but the state file names no account.";
        }

        if (cliLoggedOutSentence is not null)
        {
            yield return cliLoggedOutSentence;
        }
    }

    private static IEnumerable<string> PublishedWarnings(DashboardSnapshot published)
    {
        if (published.LastReconciliation is { SwitchingBlocked: true } blocked)
        {
            yield return blocked.JournalOutcome;
        }

        if (published.HandOffBanner is string inTransit)
        {
            yield return inTransit;
        }
    }

    private ApiKeyAutoRotationView? AutoRotationView()
    {
        if (_apiKeyAutoRotation is null)
        {
            return null;
        }

        ApiKeyAutoRotationSnapshot autoState = _apiKeyAutoRotation.State;
        return new ApiKeyAutoRotationView(
            _apiKeyAutoRotation.IsEnabled,
            (int)_apiKeyAutoRotation.PollInterval.TotalMinutes,
            _apiKeyAutoRotation.InProgress,
            [.. autoState.DisabledOrganizations.Order(StringComparer.OrdinalIgnoreCase)],
            autoState.LastCheckedAt,
            autoState.LastSummary,
            autoState.LastError);
    }

    private static string ExhaustedKeysWarning(IReadOnlyList<string> disabledOrgs, Roster roster, DateTimeOffset capturedAt)
    {
        DateTimeOffset? soonestReset = roster.Entries
            .Select(entry => ApiCreditPool.NextResetIfExhausted(entry, capturedAt))
            .Where(static reset => reset is not null)
            .Min();
        string resetPhrase = soonestReset is DateTimeOffset next
            ? $" Next credit reset: {next.UtcDateTime:yyyy-MM-dd HH:mm} UTC."
            : string.Empty;
        ConfigurationSwitchDefinition costGate = ConfigurationSwitchCatalog.Default.CostGate;
        return $"All eligible promo API keys are exhausted; {costGate.Name}={costGate.StoppedValueText} set in {string.Join(", ", disabledOrgs)}.{resetPhrase}";
    }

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

        Result<ClaudeAuthStatus, string> status = await _authStatus.ReadAsync(_options.LiveConfigDirectory, cancellationToken);
        SubscriptionTierVerdict verdict = _tierPolicy.Evaluate(status.IsSuccess ? status.Value : null, liveAccount).Verdict;
        if (verdict == SubscriptionTierVerdict.Unknown)
        {
            return false;
        }

        bool refused = verdict == SubscriptionTierVerdict.Refused;
        _liveSeatJudgment = new LiveSeatJudgment(live.Value, liveAccount.OrganizationRateLimitTier, refused, _timeProvider.GetUtcNow());
        return refused;
    }

    private bool JudgmentStillApplies(LiveSeatJudgment judged, AccountEmail live, OAuthAccountBlock liveAccount) =>
        string.Equals(judged.Email, live.Value, StringComparison.Ordinal)
        && string.Equals(judged.RateLimitTier, liveAccount.OrganizationRateLimitTier, StringComparison.Ordinal)
        && _timeProvider.GetUtcNow() - judged.ReadAt < LiveSeatJudgmentLifetime;

    private sealed record LiveSeatJudgment(string Email, string? RateLimitTier, bool Refused, DateTimeOffset ReadAt);

    private async Task<(CredentialPair? Pair, bool Unreadable)> ReadLivePairAsync(CancellationToken cancellationToken)
    {
        try
        {
            CredentialPair? pair = await _pairs.ReadLiveAsync(cancellationToken);
            ForgetUnreadable(_options.LiveConfigDirectory);
            return (pair, false);
        }
        catch (InvalidDataException exception) when (CliLogoutMonitor.IsTokenAbsence(exception))
        {
            return (null, false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            WarnUnreadableOnce(_options.LiveConfigDirectory, exception.Message, live: true);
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

    private IEnumerable<string> QuarantinedFamilies()
    {
        string root = _options.SupersededQuarantineDirectory;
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

    private static int Position(LimitKind kind) => kind switch
    {
        LimitKind.Session => 0,
        LimitKind.WeeklyAll => 1,
        LimitKind.WeeklyScoped => 2,
        _ => 3,
    };

    private static string Wire(AlertLevel level) => level switch
    {
        AlertLevel.Warning => "warning",
        AlertLevel.Critical => "critical",
        _ => throw new ArgumentOutOfRangeException(nameof(level)),
    };

    private static string Wire(QuotaSource source) => source switch
    {
        QuotaSource.StatuslineSnapshot => "snapshot",
        QuotaSource.OnDemandRefresh => "refresh",
        _ => "cached",
    };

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
                    _state.Publish(current => current.WithoutObservedSidePreSwitchWindows(side.Side, before));
                }
            }

            _quota.RecordObservation(UsageSnapshot.FromStatusline(sideTee, named));
        }
    }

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

            _state.Publish(current => current.WithoutObservedPreSwitchWindows(before));
        }

        return (UsageSnapshot.FromStatusline(snapshot, account), null);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "login expiry unreadable for {Folder}: {Reason}")]
    private partial void LogLoginExpiryUnreadable(string folder, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "live credentials unreadable: {Reason}")]
    private partial void LogLiveCredentialsUnreadable(string reason);
}
