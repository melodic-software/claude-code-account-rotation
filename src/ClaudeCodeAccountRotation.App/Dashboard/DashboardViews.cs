using System.Collections.Immutable;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Dashboard;

/// <summary>
/// What the page renders. No token field exists on any of these types.
/// <para>
/// <c>Banner</c> is the reconciliation banner. The page treats it as a warning
/// and disables every Switch while it is set. <c>Setup</c> is a different
/// field: one sentence naming the next control while the roster has no
/// account that is not paused and is either live or already logged in. It
/// disables nothing, and it is not a warnings-list entry.
/// </para>
/// </summary>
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
    IReadOnlyList<string> TokenOnlyRolePrefixes,
    LaneCatalogView LaneCatalog,
    ApiKeyAutoRotationView? ApiKeyAutoRotation = null,
    string? MachineLabel = null,
    string? Version = null,
    string? MachineId = null,
    bool SyncPaused = false,
    IReadOnlyList<RemotePeerDashboardView>? RemotePeers = null,
    string? LocalSide = null);

/// <summary>One reported side on a paired remote peer, sourced non-blockingly from <see cref="Fleet.PeerTelemetryCache"/>.</summary>
internal sealed record RemotePeerSideView(
    string Side,
    bool Online,
    string? LiveAccount,
    string? Detail,
    bool CanRelease = false);

/// <summary>Cached live status and sides of one paired remote peer for the dashboard rail and Fleet view.</summary>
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

/// <summary>One machine/side currently holding an account active across the fleet.</summary>
internal sealed record AccountHolderView(
    string MachineId,
    string MachineLabel,
    string Side,
    bool IsLocal,
    bool Online);

/// <summary>Per-remote-side switch and release readiness for one account card.</summary>
internal sealed record RemoteSwitchTargetView(
    string MachineId,
    string MachineLabel,
    string Side,
    string State,
    bool CanSwitch,
    bool CanRelease,
    string? Reason = null);

/// <summary>Opt-in CI Console API key auto-rotation status as the page reads it.</summary>
internal sealed record ApiKeyAutoRotationView(
    bool Enabled,
    int PollIntervalMinutes,
    bool InProgress,
    IReadOnlyList<string> DisabledOrganizations,
    DateTimeOffset? LastCheckedAt,
    string? LastSummary,
    string? LastError);

/// <summary>
/// The lane catalog as the store holds it, never read for this view: whether
/// one is configured and where, when it was read, the last read's failure,
/// and each role, with no key secret for a role that is not keyed, then each
/// configured extra token secret the catalog does not already list.
/// </summary>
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

    /// <summary>The category of an extra token secret, which the catalog does not list.</summary>
    public const string ExtraCategory = "extra";
}

/// <summary>One catalog role as the page reads it.</summary>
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

/// <summary>
/// One account's window past a threshold: <c>Window</c> is the window's label
/// (5-hour, 7-day, or a model's weekly window), <c>Level</c> is <c>warning</c>
/// or <c>critical</c>, and <c>Threshold</c> the percentage that level stands
/// for. <c>AlertsComputedAt</c> on the dashboard says when the list was
/// computed, null before it ever was; <c>AlertThresholds</c> are where a CI-role
/// account's 7-day meter marks them. <c>BestSpare</c> is the account
/// <see cref="UsageAlerts.BestSpare"/> names, the one the desktop notification
/// names, from the figures the cards show now; null when none qualifies. The
/// page offers Assign to best spare for it.
/// </summary>
internal sealed record AlertView(string Account, string Level, decimal Percent, decimal Threshold, string Window, string? BestSpare);

internal sealed record LiveAccountView(string? Email, bool HasCredentials, string? Fingerprint);

/// <summary>
/// One account as the page renders it.
/// <para>
/// <c>Standing</c> and <c>NextResetAt</c> say where the server placed this card
/// in the list and why, so the page states the wait without re-deriving it.
/// <c>Standing</c> is the group the account is in, a lower-case word because the
/// app configures no JSON enum converter, and <c>NextResetAt</c> is the instant
/// the card sorted by: when the account frees up, or null when there is no wait
/// to state or none that can be dated. <c>LimitedModel</c> is the label of the
/// spent model-scoped window ("Fable") on a <c>model-limited</c> card, else null.
/// </para>
/// <para>
/// <c>LoginExpiresAt</c> is when the login itself runs out: the
/// <c>refreshTokenExpiresAt</c> of the account's credential pair, live or
/// parked. <c>LoggedInAt</c> is when that login was last made: the
/// <c>profileFetchedAt</c> the CLI stamped on the account block, read from the
/// state file for the live account and from <c>profile.json</c> for a parked
/// one. Either is null when its source is absent, carries no such instant, or
/// cannot be read, and the page leaves that half of its line off.
/// <c>LoginDead</c> says the token endpoint refused this card's parked refresh
/// token whatever <c>LoginExpiresAt</c> says, so the page treats the login as
/// expired: no Switch, and the login offered.
/// <c>LoginPaused</c> says the pair holds the lapsing mark a run of
/// unexplained 400s leaves: Switch stays offered, because the switch retries
/// the login first, and the login is offered beside it.
/// <c>LiveOn</c> names an online side that reports this parked account as its
/// live one, or null. The page then offers no login here: that side holds a
/// live family of the account, and a second one here is the duplicate the
/// store refuses. A dead pair parked here is set aside by the next hand-off.
/// </para>
/// <para>
/// <c>Slot</c> is what this account's slot in the shared store holds, as one
/// plain lower-case word, or null when the store is not shared. It says where
/// the pair is; <c>Chip</c> is how the page says it, in the vocabulary design
/// 12 fixes: <c>live here</c>, <c>parked</c>, <c>in use by wsl</c> (with
/// <c>(offline)</c> when that side is not answering) and
/// <c>in transit to wsl</c>. A slot nothing has ever been parked in carries no
/// chip, because the card's own credential word already says "needs login".
/// </para>
/// <para>
/// <c>CanSwitchHere</c> and <c>OfferedTo</c> are the two switch controls'
/// enabled state, decided here rather than in the browser: this side's Switch
/// button, and the sides whose picker may offer this account. Both are false
/// or empty for a pair another side holds or one in transit, which is R6's
/// "the page disables the button"; the planner refuses it anyway when the
/// button is bypassed.
/// </para>
/// <para>
/// <c>HeldAway</c> is the one fact the page still branches on: a slot whose
/// pair is on the other side has no login to renew and nothing to remove here.
/// </para>
/// <para>
/// <c>CliLoggedOut</c> is the live card's blocking sentence when the live
/// credential file went from a parsed pair to one that lacks tokens, or null.
/// The sentence carries the UTC time of that read. While a logout stands, no
/// card offers Switch: <c>CanSwitchHere</c> is false and <c>OfferedTo</c> is
/// empty. Refresh and Pause are left as they are for every other blocking state.
/// </para>
/// <para>
/// <c>LoggedOutOn</c> names the side whose CLI logged out of this account while
/// that side held it, or null. <c>CliLoggedOut</c> then carries that side's
/// sentence, and the page offers the login: a release of that side first,
/// which frees the slot, then the ordinary login.
/// </para>
/// <para>
/// <c>BrowserProfileWarning</c> is set when another roster entry names the same
/// browser and browser profile directory as this card's roster entry, naming
/// every other address that shares it so the operator can change one in Edit
/// before logging in; null otherwise.
/// </para>
/// <para>
/// Every optional member carries a default, so a route that hands back a card
/// for an account nothing has read constructs one unchanged.
/// </para>
/// </summary>
/// <summary>
/// Token-free summary of one OAuth session family belonging to an account.
/// </summary>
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
    IReadOnlyList<RemoteSwitchTargetView>? RemoteTargets = null);

/// <summary>
/// The roster entry behind a card, or null when the account is on the machine
/// but not on the roster: that is the state Adopt exists to end.
/// <para>
/// <see cref="CiRoles"/> are the CI roles the account backs.
/// <see cref="CiTokenGeneratedOn"/> is the date of its newest CI token, and is
/// null on every card but those backing a token half or carrying a marker set
/// by hand. <see cref="CiTokenSecret"/> names the token secret set last, and is
/// null for a marker set by hand.
/// </para>
/// </summary>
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
    DateTimeOffset? ApiCreditResetsAt = null);

/// <summary>A CI secret as the page reads it: its name, and exactly one of a repository or an organization.</summary>
internal sealed record CiTokenSecretView(string Name, string? Repository, string? Organization);

/// <summary>
/// One CI role an account backs, as the page reads it: what to call it, where
/// its secrets live, their names (no key secret for a token-only role), and when
/// each half was set from this account.
/// </summary>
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

/// <summary>
/// One browser profile the machine already has, for the roster's profile
/// picker. The browser is lowercased the way a roster entry's is, so the page
/// compares the two without knowing about .NET enum casing.
/// </summary>
internal sealed record BrowserProfileView(string Browser, string Directory, string Name, string? Email);

/// <summary>
/// One account's quota as the card shows it: where the newest figures came
/// from, when they were taken, one row per bucket, and the usage-credits line.
/// <para>
/// A card is merged per bucket across every source that has numbers for the
/// account (the live session's statusline tee, an on-demand read, a cached read
/// from before the last restart), so <see cref="Source"/> and
/// <see cref="CapturedAt"/> name the newest source that contributed a row and a
/// row taken from an older one says so itself. Letting the newest whole snapshot
/// win instead would blank the scoped row every time a live session writes the
/// tee, which carries only two of the buckets.
/// </para>
/// </summary>
internal sealed record UsageView(
    string? Source,
    DateTimeOffset? CapturedAt,
    IReadOnlyList<UsageLimitView> Limits,
    UsageCreditsView? Credits)
{
    /// <summary>
    /// The card of an account nothing has numbers for: the rows the page always
    /// shows, every one of them unknown, and no "as of" line. Shared, so a card
    /// handed back by a roster edit carries the same shape a refreshed one does
    /// and the always-three-rows invariant lives on the server rather than in the
    /// browser.
    /// </summary>
    public static UsageView Unread { get; } = new(
        Source: null,
        CapturedAt: null,
        [.. UsageBuckets.Always.Select(UsageLimitView.Unknown)],
        Credits: null);
}

/// <summary>
/// One bucket on a card: the generic row the page renders whatever the endpoint
/// calls the window.
/// <para>
/// Three flags say what the row knows, and the page reads them in this order.
/// <see cref="NotApplicable"/> true means the account's newest live usage read
/// (not one restored from the cache) lists no such window, and nothing newer carries one: the plan has none (an
/// Ultra plan has no 5-hour window), which renders as "n/a". The row is dated
/// by that read, and <see cref="Known"/> stays false, so a page that predates
/// the flag still reads it as unknown. <see cref="Known"/> false otherwise means
/// no source carried this bucket at all, which renders as "unknown".
/// <see cref="WindowReset"/> true means a source did carry
/// it but the window has reset since it was captured, so <see cref="Percent"/>
/// is null and the card says so rather than showing a figure that now measures
/// nothing. Otherwise the percentage stands.
/// </para>
/// <para>
/// <see cref="Source"/> and <see cref="CapturedAt"/> are set only when this row
/// came from a different source than the card's own; otherwise the card's one
/// "as of" line speaks for it.
/// </para>
/// </summary>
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
    /// <summary>A row for a bucket no source carried: named and ordered, and admittedly unknown.</summary>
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

/// <summary>The usage-credits block: whether extra usage is on, why not, and whether the spend limit stopped it.</summary>
internal sealed record UsageCreditsView(bool Enabled, string? DisabledReason, bool SpendLimitReached);

/// <summary>
/// How one account's last turn in a refresh pass went, or <c>idle</c> before
/// there has been one. <see cref="State"/> is the outcome kind in kebab-case
/// because the app configures no JSON enum converter: every enum-shaped field on
/// this page is a string on the wire.
/// </summary>
internal sealed record RefreshStateView(string State, string? Message, DateTimeOffset? RetryAt)
{
    /// <summary>Nothing has read this account yet, and nothing refused to.</summary>
    public static RefreshStateView Idle { get; } = new("idle", Message: null, RetryAt: null);
}

/// <summary>
/// The pass as a whole rather than one card's share of it: whether one is
/// running, when the host lockout that refuses every read lifts, and one line on
/// what the last pass came to.
/// </summary>
internal sealed record RefreshView(bool InProgress, DateTimeOffset? LockedUntil, string? Summary);

/// <summary>
/// The buckets a card always shows a row for, in the order it shows them, as
/// empty limits whose only job is to name and label a row no source carried.
/// The raw kinds are the usage endpoint's own words, which is what lets a
/// placeholder and a real row be recognized as the same bucket.
/// <para>
/// The scoped bucket is the generic weekly-scoped window with no display name,
/// which <see cref="UsageLimit.Label"/> renders as "scoped". The model behind it
/// is never named here: a card says what the endpoint called it, or nothing.
/// </para>
/// </summary>
internal static class UsageBuckets
{
    public static UsageLimit Session { get; } = Empty("session", LimitKind.Session);

    public static UsageLimit WeeklyAll { get; } = Empty("weekly_all", LimitKind.WeeklyAll);

    public static UsageLimit WeeklyScoped { get; } = Empty("weekly_scoped", LimitKind.WeeklyScoped);

    public static IReadOnlyList<UsageLimit> Always { get; } = [Session, WeeklyAll, WeeklyScoped];

    private static UsageLimit Empty(string rawKind, LimitKind kind) =>
        new(rawKind, kind, Group: null, Percent: 0, Severity: null, ResetsAt: null, ScopeDisplayName: null, IsActive: false);
}

/// <summary>
/// A completed switch. <c>RemoteControlRestarted</c> is true when the switch
/// restarted the Remote Control task under the incoming account;
/// <c>RemoteControlWarning</c> says why a task that was running was not
/// restarted, with the commands that restart it by hand.
/// </summary>
internal sealed record SwitchOutcomeView(
    string Now,
    string? ParkedAs,
    string? CliEmail,
    string? CliError,
    bool IdentityMismatchWarning,
    DateTimeOffset At,
    bool RemoteControlRestarted = false,
    string? RemoteControlWarning = null);

/// <summary>
/// The Remote Control task the page asks about before a switch: its name, or
/// null when none is configured; whether it is running, or null with
/// <c>Error</c> when that could not be read.
/// </summary>
internal sealed record RemoteControlView(string? Task, bool? Running, string? Error = null);

internal sealed record ActiveClaudeSessionView(int ProcessId, string ProcessName);

internal sealed record ActiveClaudeSessionsView(
    int Count,
    IReadOnlyList<ActiveClaudeSessionView> Sessions,
    string? ProbeError);

/// <summary>
/// A refused switch as the page reads it: the enum name, which is the stable
/// handle an operator can search for, and one sentence saying what happened.
/// <para>
/// Every route that refuses a switch answers in this vocabulary, so the same
/// refusal reads the same whether it came from this side's switch or the other
/// side's. Every member is named and the default throws, following
/// <see cref="DashboardAssembler"/>'s own rule for the wire: a member added
/// later would otherwise reach the page as its bare enum name, which is the
/// thing this type exists to stop.
/// </para>
/// </summary>
internal sealed record SwitchRefusalView(
    string Refusal,
    string Message,
    bool NeedsAdditionalSession = false,
    IReadOnlyList<string>? ActiveHolders = null,
    IReadOnlyList<ActiveClaudeSessionView>? ActiveSessions = null)
{
    public static SwitchRefusalView Of(SwitchRefusal refusal, IReadOnlyList<string>? activeHolders = null) => new(
        refusal.ToString(),
        Describe(refusal),
        NeedsAdditionalSession: refusal == SwitchRefusal.NoFreeSessionFamily,
        ActiveHolders: refusal == SwitchRefusal.NoFreeSessionFamily ? activeHolders ?? [] : activeHolders);

    public static SwitchRefusalView OfActiveSessions(IReadOnlyList<ActiveClaudeSession> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        int count = sessions.Count;
        string noun = count == 1 ? "session is" : "sessions are";
        string message = count + " active Claude Code " + noun
            + " running on this machine. Wait for active workflows to drain before switching, or retry with force=true to switch anyway.";
        ActiveClaudeSessionView[] views = [.. sessions.Select(static s => new ActiveClaudeSessionView(s.ProcessId, s.ProcessName))];
        return new SwitchRefusalView(
            SwitchRefusal.ActiveSessionsRunning.ToString(),
            message,
            ActiveSessions: views);
    }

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
        SwitchRefusal.PeerDidNotImport => "That side did not complete the import, so the account has been put back in its slot.",
        SwitchRefusal.ForeignFamily => "That side is signed in to that account with a second token family, made when it was logged in again here while that side was unreachable, or by a login in that side's own CLI. Switching that side away would hand the family back to a slot that now belongs to another one. Switch again with quarantine to move that family into quarantine instead, where it is kept and never used.",
        SwitchRefusal.NothingToRelease => "That side is answering and holds no account, so there is nothing to hand back.",
        SwitchRefusal.LiveNameStale => "The state file names a different account from the one whose pair is live: a running Claude Code session wrote an older identity back, and no saved identity for the live account was found to put it right. Log in again from the CLI, or switch from a session that names the live account; the log names both accounts.",
        SwitchRefusal.SideLiveAccountAmbiguous => "That side names an account as live whose pair is still parked here, and the pair it reports matches nothing this store handed it, so nothing can say which account would leave. Press Refresh first: when that side's CLI logged in over an account handed to it, the refresh records that login as a second family, and the switch then offers to quarantine it. Otherwise log out of Claude Code on that side (/logout in its CLI), then switch; the log names the account and the pair.",
        SwitchRefusal.MutationInProgress => "Another credential change is in progress.",
        SwitchRefusal.RefreshInProgress => "A usage refresh is reading this machine's accounts right now; switch again when it finishes.",
        SwitchRefusal.LoginInProgress => "A login is running against one of those folders; finish it or let it expire first.",
        SwitchRefusal.ActiveSessionsRunning => "Active Claude Code sessions are running on this machine. Let active workflows finish or drain before switching, or retry with force=true to switch anyway.",
        _ => throw new ArgumentOutOfRangeException(nameof(refusal)),
    };
}

/// <summary>
/// A login in flight, as the page sees it. The sign-in URL is an authorize URL
/// and carries no token; the message comes from the runner's fixed vocabulary,
/// so neither the one-time code nor the CLI's own output ever reaches here.
/// </summary>
internal sealed record LoginSessionView(
    string Id,
    string Email,
    string State,
    string? Message,
    string? SignInUrl,
    string? BrowserError,
    DateTimeOffset ExpiresAt,
    string? SessionFamily = null);

/// <summary>
/// One publication of the values held across requests. A reader that takes this
/// reference sees the reconciliation report, the hand-off line, and the
/// pre-switch windows together.
/// <para>
/// <c>HandOffBanner</c> is what the last hand-off reconciliation left
/// standing, or null when it left nothing: a claim the other side has not
/// answered for is a pair the operator can see nowhere else, since the slot is
/// claimed and neither side holds it yet. It is a warning rather than the
/// banner because it blocks nothing on this side; the account's own card
/// already says <c>in-transit</c>.
/// </para>
/// <para>
/// <c>PreSwitchWindows</c> is the windows the tee held immediately before
/// the last switch this tool performed. A session that was mid-turn at switch
/// time bills its response to the outgoing account and then writes those
/// windows under the incoming account's name, so a snapshot still carrying
/// these reset times belongs to the account that just left, whatever it says.
/// Cleared by the first snapshot whose reset times differ.
/// ponytail: in memory, like the reconciliation report beside it. A restart
/// forgets the stash, and the worst case is one stale card until the next
/// statusline write.
/// </para>
/// </summary>
internal sealed record DashboardSnapshot(
    ReconciliationReport? LastReconciliation,
    string? HandOffBanner,
    PreSwitchWindows? PreSwitchWindows,
    ImmutableDictionary<SideName, PreSwitchWindows>? SidePreSwitchWindows = null)
{
    /// <summary>Nothing published yet.</summary>
    public static DashboardSnapshot Empty { get; } = new(null, null, null);

    /// <summary>
    /// The same marker for another side of this machine: the windows that
    /// side's tee held just before the leader switched it. A session there that
    /// was mid-turn writes them back under the incoming account's name exactly
    /// as on Windows. Null removes the side's marker.
    /// </summary>
    public DashboardSnapshot WithSidePreSwitchWindows(SideName side, PreSwitchWindows? windows)
    {
        ImmutableDictionary<SideName, PreSwitchWindows> markers = SidePreSwitchWindows ?? ImmutableDictionary<SideName, PreSwitchWindows>.Empty;
        return this with { SidePreSwitchWindows = windows is null ? markers.Remove(side) : markers.SetItem(side, windows) };
    }

    /// <summary>Drops a side's marker when it is still the instance <paramref name="observed"/> names.</summary>
    public DashboardSnapshot WithoutObservedSidePreSwitchWindows(SideName side, PreSwitchWindows observed) =>
        SidePreSwitchWindows is { } markers && markers.TryGetValue(side, out PreSwitchWindows? current) && ReferenceEquals(current, observed)
            ? this with { SidePreSwitchWindows = markers.Remove(side) }
            : this;

    /// <summary>
    /// Drops the pre-switch marker when it is the instance <paramref name="observed"/>
    /// names. A later switch can publish the same two reset times in a new instance;
    /// record equality would treat that as the marker this poll observed and clear it.
    /// </summary>
    public DashboardSnapshot WithoutObservedPreSwitchWindows(PreSwitchWindows observed) =>
        ReferenceEquals(PreSwitchWindows, observed)
            ? this with { PreSwitchWindows = null }
            : this;
}

/// <summary>
/// The slot those values are published through. Writers swap in one
/// <see cref="DashboardSnapshot"/>; readers copy that reference out.
/// </summary>
internal sealed class DashboardState
{
    private DashboardSnapshot _published = DashboardSnapshot.Empty;

    /// <summary>The latest publication.</summary>
    public DashboardSnapshot Read() => Volatile.Read(ref _published);

    /// <summary>
    /// Publishes the snapshot <paramref name="update"/> builds from the
    /// publication it replaces. The function may run again when another write
    /// lands first, so it only builds the next snapshot.
    /// </summary>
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

/// <summary>The outgoing account's last known reset times, kept only to disown them.</summary>
internal sealed record PreSwitchWindows(DateTimeOffset? FiveHourResetsAt, DateTimeOffset? SevenDayResetsAt)
{
    public bool StillCarriedBy(StatuslineSnapshot snapshot) =>
        FiveHourResetsAt == snapshot.FiveHourResetsAt && SevenDayResetsAt == snapshot.SevenDayResetsAt;
}
