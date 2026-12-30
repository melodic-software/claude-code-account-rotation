using System.Collections.Immutable;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Dashboard;

internal sealed record DashboardView(
    LiveAccountView? LiveAccount,
    IReadOnlyList<AccountCardView> Accounts,
    string? Banner,
    string? Setup,
    IReadOnlyList<string> Warnings,
    DateTimeOffset CapturedAt,
    RefreshView Refresh,
    IReadOnlyList<AlertView> Alerts,
    DateTimeOffset? AlertsComputedAt,
    IReadOnlyList<decimal> AlertThresholds,
    IReadOnlyList<string>? TokenOnlyRolePrefixes,
    LaneCatalogView LaneCatalog,
    ApiKeyAutoRotationView? ApiKeyAutoRotation = null,
    string? MachineLabel = null,
    string? Version = null,
    string? MachineId = null,
    bool SyncPaused = false,
    IReadOnlyList<RemotePeerDashboardView>? RemotePeers = null,
    string? LocalSide = null,
    IReadOnlyList<CiLaneAttributionSummary>? CiLaneAttribution = null,
    IReadOnlyList<SideLineView>? Sides = null,
    CiRecommendationsView? CiRecommendations = null);

internal sealed record CiRolePicksView(
    string? KeyedAccount,
    string? TokenOnlyAccount);

internal sealed record CiRecommendationsView(
    CiRolePicksView AvoidLiveHolders,
    CiRolePicksView AllowLiveOverlap);

internal sealed record RemotePeerSideView(
    string Side,
    bool Online,
    string? LiveAccount,
    string? Detail,
    bool CanRelease = false);

internal sealed record RemotePeerDashboardView(
    string MachineId,
    string Label,
    bool Online,
    bool Paused,
    DateTimeOffset? LastSeenAt,
    DateTimeOffset? LastSyncedAt,
    string? LastSyncError,
    string? Version,
    bool VersionDrift,
    IReadOnlyList<RemotePeerSideView> Sides,
    bool CanRemoteSwitch = false);

internal sealed record AccountHolderView(
    string MachineId,
    string MachineLabel,
    string Side,
    bool IsLocal,
    bool Online);

internal sealed record RemoteSwitchTargetView(
    string MachineId,
    string MachineLabel,
    string Side,
    string State,
    bool CanSwitch,
    bool CanRelease,
    string? Reason = null);

internal sealed record ApiKeyAutoRotationView(
    bool Enabled,
    int PollIntervalMinutes,
    bool InProgress,
    IReadOnlyList<string> DisabledOrganizations,
    DateTimeOffset? LastCheckedAt,
    string? LastSummary,
    string? LastError);

internal sealed record LaneCatalogView(
    bool Configured,
    LaneCatalogSource? Source,
    DateTimeOffset? ReadAt,
    string? Error,
    string? Organization,
    IReadOnlyList<LaneCatalogRoleView> Roles)
{
    public static LaneCatalogView Of(LaneCatalogStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        LaneCatalogSnapshot held = store.Snapshot;
        LaneCatalog? catalog = held.Catalog;
        return new LaneCatalogView(
            store.Source is not null,
            store.Source,
            held.ReadAt,
            held.Error,
            catalog?.Organization,
            catalog is null ? [] : [.. catalog.Roles.Select(role =>
            {
                CiRole named = new(role.Prefix, CiSecretScope.Organization, catalog.Organization);
                bool keyed = catalog.IsKeyed(named) == true;
                return new LaneCatalogRoleView(
                    role.Id,
                    role.Prefix,
                    catalog.Organization,
                    named.TokenSecretName,
                    keyed ? named.KeySecretName : null,
                    keyed,
                    role.Category,
                    [.. role.Lanes.Select(static lane => lane.Id)],
                    role.Lanes.Count(static lane => lane.IsCanonicalCapability));
            }).Concat(store.ExtraRoles(catalog)
                .Where(extra => !catalog.Roles.Any(role => string.Equals(role.Prefix, extra.Prefix, StringComparison.OrdinalIgnoreCase)))
                .Select(static extra => new LaneCatalogRoleView(
                extra.TokenSecretName.ToLowerInvariant(), extra.Prefix, extra.Owner, extra.TokenSecretName, null, Keyed: false, ExtraCategory, [])))]);
    }

    public const string ExtraCategory = "extra";
}

internal sealed record LaneCatalogRoleView(
    string Id,
    string Prefix,
    string Organization,
    string TokenSecret,
    string? KeySecret,
    bool Keyed,
    string Category,
    IReadOnlyList<string> Lanes,
    int CanonicalLaneCount = 0);

internal sealed record AlertView(string Account, string Level, decimal Percent, decimal Threshold, string Window, string? BestSpare);

internal sealed record LiveAccountView(string? Email, bool HasCredentials, string? Fingerprint);

internal sealed record SessionFamilyView(
    string Id,
    string State,
    string? HeldBy = null);

internal sealed record AccountCardView(
    string Email,
    bool IsLive,
    bool HasCredentials,
    string? Folder,
    UsageView Usage,
    string? UsageNote,
    RefreshStateView Refresh,
    RosterEntryView? Roster = null,
    string Standing = "unread",
    DateTimeOffset? NextResetAt = null,
    DateTimeOffset? LoginExpiresAt = null,
    DateTimeOffset? LoggedInAt = null,
    string? Slot = null,
    string? Chip = null,
    bool CanSwitchHere = false,
    bool HeldAway = false,
    IReadOnlyList<string>? OfferedTo = null,
    string? CliLoggedOut = null,
    string? LoggedOutOn = null,
    string? LimitedModel = null,
    bool LoginDead = false,
    string? LiveOn = null,
    bool LoginPaused = false,
    string? BrowserProfileWarning = null,
    int SessionFamilyCount = 0,
    int ParkedSessionCount = 0,
    IReadOnlyList<string>? ActiveHolders = null,
    bool IsMultiActive = false,
    IReadOnlyList<SessionFamilyView>? SessionFamilies = null,
    IReadOnlyList<AccountHolderView>? Holders = null,
    IReadOnlyList<string>? PeerLoggedInMachines = null,
    IReadOnlyList<string>? PeerStoredSecrets = null,
    string? PeerPullAvailableFrom = null,
    IReadOnlyList<RemoteSwitchTargetView>? RemoteTargets = null,
    IReadOnlyList<string>? BrowserProfileSharedWith = null,
    bool IsBurnNow = false,
    int? BurnOrderRank = null,
    bool IsInUse = false);

internal sealed record RosterEntryView(
    string Email,
    string? Alias,
    string? Browser,
    string? BrowserProfileDirectory,
    bool Paused,
    string? Notes,
    DateOnly? CiTokenGeneratedOn = null,
    CiTokenSecretView? CiTokenSecret = null,
    IReadOnlyList<CiRoleView>? CiRoles = null,
    DateOnly? ConsoleApiKeySetOn = null,
    DateOnly? AdminKeySetOn = null,
    bool BacksCiRole = false,
    DateOnly? CostSettingsConfirmedOn = null,
    DateOnly? CiTokenStoredOn = null,
    int? ApiCreditResetDay = null,
    DateTimeOffset? ApiCreditExhaustedAt = null,
    bool ApiCreditExhausted = false,
    DateTimeOffset? ApiCreditResetsAt = null,
    bool AcknowledgeSharedBrowserProfile = false,
    string SubscriptionStatus = SubscriptionStatuses.ActiveWire);

internal sealed record CiTokenSecretView(string Name, string? Repository, string? Organization);

internal sealed record CiRoleView(
    string Name,
    string Prefix,
    string? Repository,
    string? Organization,
    string TokenSecret,
    string? KeySecret,
    DateOnly? TokenSetOn,
    DateTimeOffset? TokenSetAt,
    DateOnly? KeySetOn,
    DateTimeOffset? KeySetAt);

internal sealed record BrowserProfileView(string Browser, string Directory, string Name, string? Email);

internal sealed record UsageView(
    string? Source,
    DateTimeOffset? CapturedAt,
    IReadOnlyList<UsageLimitView> Limits,
    UsageCreditsView? Credits)
{
    public static UsageView Unread { get; } = new(
        Source: null,
        CapturedAt: null,
        [.. UsageBuckets.Always.Select(UsageLimitView.Unknown)],
        Credits: null);
}

internal sealed record UsageLimitView(
    string Kind,
    string Label,
    double? Percent,
    DateTimeOffset? ResetsAt,
    string? Severity,
    string? Source,
    DateTimeOffset? CapturedAt,
    bool Known,
    bool WindowReset,
    bool NotApplicable = false)
{
    public static UsageLimitView Unknown(UsageLimit bucket)
    {
        ArgumentNullException.ThrowIfNull(bucket);
        return new UsageLimitView(
            bucket.RawKind,
            bucket.Label,
            Percent: null,
            ResetsAt: null,
            Severity: null,
            Source: null,
            CapturedAt: null,
            Known: false,
            WindowReset: false);
    }
}

internal sealed record UsageCreditsView(bool Enabled, string? DisabledReason, bool SpendLimitReached);

internal sealed record RefreshStateView(
    string State,
    string? Message,
    DateTimeOffset? RetryAt,
    string? FailureReason = null,
    DateTimeOffset? RecordedAt = null,
    string? RecoveryHint = null)
{
    public static RefreshStateView Idle { get; } = new("idle", Message: null, RetryAt: null);
}

internal sealed record RefreshView(bool InProgress, DateTimeOffset? LockedUntil, string? Summary);

internal static class UsageBuckets
{
    public static UsageLimit Session { get; } = Empty("session", LimitKind.Session);

    public static UsageLimit WeeklyAll { get; } = Empty("weekly_all", LimitKind.WeeklyAll);

    public static UsageLimit WeeklyScoped { get; } = Empty("weekly_scoped", LimitKind.WeeklyScoped);

    public static IReadOnlyList<UsageLimit> Always { get; } = [Session, WeeklyAll, WeeklyScoped];

    private static UsageLimit Empty(string rawKind, LimitKind kind) =>
        new(rawKind, kind, Group: null, Percent: 0, Severity: null, ResetsAt: null, ScopeDisplayName: null, IsActive: false);
}

internal sealed record SwitchOutcomeView(
    string Now,
    string? ParkedAs,
    string? CliEmail,
    string? CliError,
    bool IdentityMismatchWarning,
    DateTimeOffset At,
    bool RemoteControlRestarted = false,
    string? RemoteControlWarning = null);

internal sealed record RemoteControlView(string? Task, bool? Running, string? Error = null);

internal sealed record SwitchRefusalView(
    string Refusal,
    string Message,
    bool NeedsAdditionalSession = false,
    IReadOnlyList<string>? ActiveHolders = null)
{
    public static SwitchRefusalView Of(SwitchRefusal refusal, IReadOnlyList<string>? activeHolders = null) => new(
        refusal.ToString(),
        Describe(refusal),
        NeedsAdditionalSession: refusal == SwitchRefusal.NoFreeSessionFamily,
        ActiveHolders: refusal == SwitchRefusal.NoFreeSessionFamily ? activeHolders ?? [] : activeHolders);

    private static string Describe(SwitchRefusal refusal) => refusal switch
    {
        SwitchRefusal.TargetIsLiveDirectory => "The target folder is the live config directory.",
        SwitchRefusal.TargetHasNoCredentials => "That account has no parked credentials; log in first.",
        SwitchRefusal.TargetHasNoAccountBlock => "That profile folder carries no account identity.",
        SwitchRefusal.AlreadyOnTarget => "That account is already live.",
        SwitchRefusal.SharesLiveRefreshToken => "That parked pair belongs to the live token family; a second holder is never created.",
        SwitchRefusal.RefreshLockPresent => "A session is refreshing its token right now; try again in a moment.",
        SwitchRefusal.TargetStrandedInRecovery => "This account's credentials are stranded in recovery after a failed refresh; a restart or a per-card refresh restores them.",
        SwitchRefusal.TargetLoginExpired => "That account's login has expired or Anthropic rejected it; click Log in again on its card.",
        SwitchRefusal.LoginRetryNotSent => "That account's login is paused, and Switch could not retry it now: the request budget, a rate-limit lockout, another credential change, or the token endpoint not answering. Try again in a minute, or click Log in again on its card.",
        SwitchRefusal.SwitchingBlockedByManagedPolicy => "A device-managed login policy pins this machine to one organization.",
        SwitchRefusal.ManagedPolicyUnreadable => "A device-managed login policy exists but could not be read; switching stays off until it can be.",
        SwitchRefusal.LiveIdentityUnverified => "The live identity could not be verified; see the banner.",
        SwitchRefusal.CliLoggedOut => "The CLI logged out of the live account. Log in again before switching.",
        SwitchRefusal.SideLoggedInAgain => "That side did not log out: its CLI holds a login again, or a credential file this tool could not read. The account stays with that side.",
        SwitchRefusal.HeldByOtherSide => "The other side of this machine has that account's pair in its own live directory. Switch that side off it first: a token family is moved, never copied.",
        SwitchRefusal.NoFreeSessionFamily => "Every token family of that account is in use on another side. Add a token family to use the account on several sides at the same time, or switch another side off it first.",
        SwitchRefusal.SlotInTransit => "A hand-off is in flight for that account or for the one this side would park, so neither pair may move until it finishes or is cancelled.",
        SwitchRefusal.OutgoingSlotHoldsPair => "The live account's own profile folder holds a credential file that could not be set aside, so the live pair has nowhere to be parked and nothing was moved. The file is not a readable pair, or it belongs to the live token family, or the quarantine could not take it; the log says which folder.",
        SwitchRefusal.SideOffline => "That side is not answering, or is not a build this one will hand a pair to; the side's own line says which. Start it and try again.",
        SwitchRefusal.ExportNotVerified => "The pair that side exported did not read back on this volume as the pair it named, so the switch was refused and nothing was swapped.",
        SwitchRefusal.AbortNotConfirmed => "The login that side exported failed its check, and that side did not cancel the import. No login was changed. The app tries again by itself; if this message comes back, restart the app on that side.",
        SwitchRefusal.CommitNotConfirmed => "That side has not finished the import, and it has not changed its login yet. The app tries again by itself; if this message comes back, restart the app on that side.",
        SwitchRefusal.PeerDidNotImport => "That side did not complete the import, so the account has been put back in its slot.",
        SwitchRefusal.ForeignFamily => "That side is signed in to that account with a second token family, made when it was logged in again here while that side was unreachable, or by a login in that side's own CLI. Switching that side away would hand the family back to a slot that now belongs to another one. Switch again with quarantine to move that family into quarantine instead, where it is kept and never used.",
        SwitchRefusal.NothingToRelease => "That side is answering and holds no account, so there is nothing to hand back.",
        SwitchRefusal.LiveNameStale => "The state file names a different account from the one whose pair is live: a running Claude Code session wrote an older identity back, and no saved identity for the live account was found to put it right. Log in again from the CLI, or switch from a session that names the live account; the log names both accounts.",
        SwitchRefusal.SideLiveAccountAmbiguous => "That side names an account as live whose pair is still parked here, and the pair it reports matches nothing this store handed it, so nothing can say which account would leave. Press Refresh first: when that side's CLI logged in over an account handed to it, the refresh records that login as a second family, and the switch then offers to quarantine it. Otherwise log out of Claude Code on that side (/logout in its CLI), then switch; the log names the account and the pair.",
        SwitchRefusal.MutationInProgress => "Another credential change is in progress.",
        SwitchRefusal.RefreshInProgress => "A usage refresh is reading this machine's accounts right now; switch again when it finishes.",
        SwitchRefusal.LoginInProgress => "A login is running against one of those folders; finish it or let it expire first.",
        _ => throw new ArgumentOutOfRangeException(nameof(refusal)),
    };
}

internal sealed record LoginSessionView(
    string Id,
    string Email,
    string State,
    string? Message,
    string? SignInUrl,
    string? BrowserError,
    DateTimeOffset ExpiresAt,
    string? SessionFamily = null);

internal sealed record DashboardSnapshot(
    ReconciliationReport? LastReconciliation,
    string? HandOffBanner,
    PreSwitchWindows? PreSwitchWindows,
    ImmutableDictionary<SideName, PreSwitchWindows>? SidePreSwitchWindows = null)
{
    public static DashboardSnapshot Empty { get; } = new(null, null, null);

    public DashboardSnapshot WithSidePreSwitchWindows(SideName side, PreSwitchWindows? windows)
    {
        ImmutableDictionary<SideName, PreSwitchWindows> markers = SidePreSwitchWindows ?? ImmutableDictionary<SideName, PreSwitchWindows>.Empty;
        return this with { SidePreSwitchWindows = windows is null ? markers.Remove(side) : markers.SetItem(side, windows) };
    }

    public DashboardSnapshot WithoutObservedSidePreSwitchWindows(SideName side, PreSwitchWindows observed) =>
        SidePreSwitchWindows is { } markers && markers.TryGetValue(side, out PreSwitchWindows? current) && ReferenceEquals(current, observed)
            ? this with { SidePreSwitchWindows = markers.Remove(side) }
            : this;

    public DashboardSnapshot WithoutObservedPreSwitchWindows(PreSwitchWindows observed) =>
        ReferenceEquals(PreSwitchWindows, observed)
            ? this with { PreSwitchWindows = null }
            : this;
}

internal sealed record SideLineView(
    string Side,
    bool Online,
    string? LiveAccount,
    string Detail,
    bool CanStart,
    string? VersionDrift = null,
    string? MachineLabel = null,
    string? Version = null);

internal sealed class DashboardState
{
    private DashboardSnapshot _published = DashboardSnapshot.Empty;

    public DashboardSnapshot Read() => Volatile.Read(ref _published);

    public void Publish(Func<DashboardSnapshot, DashboardSnapshot> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        DashboardSnapshot observed = Volatile.Read(ref _published);
        while (true)
        {
            DashboardSnapshot next = update(observed);
            DashboardSnapshot prior = Interlocked.CompareExchange(ref _published, next, observed);
            if (ReferenceEquals(prior, observed))
            {
                return;
            }

            observed = prior;
        }
    }
}

internal sealed record PreSwitchWindows(DateTimeOffset? FiveHourResetsAt, DateTimeOffset? SevenDayResetsAt)
{
    public static PreSwitchWindows? From(StatuslineSnapshot? before) =>
        before is null ? null : new PreSwitchWindows(before.FiveHourResetsAt, before.SevenDayResetsAt);

    public bool StillCarriedBy(StatuslineSnapshot snapshot) =>
        FiveHourResetsAt == snapshot.FiveHourResetsAt && SevenDayResetsAt == snapshot.SevenDayResetsAt;
}
