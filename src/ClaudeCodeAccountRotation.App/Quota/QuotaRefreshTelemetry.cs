using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Http;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Routing;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Quota;

internal sealed record QuotaRefreshCandidate(AccountEmail Email, string? FolderPath, bool IsLive)
{
    public Peer? Remote { get; init; }

    public RefreshTokenFingerprint? Expected { get; init; }

    public RemotePeerConfiguration? RemoteMeshPeer { get; init; }

    public bool LiveOnly { get; init; }
}

internal sealed record QuotaRefreshTurn(RefreshOutcome Outcome, bool EndsPass = false, bool SentRead = false);

internal sealed record GatedRefresh(RefreshOutcome? Outcome, CredentialPair? Pair, bool EndsPass = false);

internal sealed record QuotaRefreshContext(
    AccountFiles Files,
    RefreshCalls Calls,
    RefreshRecords Records,
    RefreshGate Gate,
    ILogger Logger)
{
    // The dashboard poll's identity repair also takes this gate, so a zero wait here would skip accounts at random:
    // https://github.com/melodic-software/claude-code-account-rotation/blob/a04e934036cf31df26fbe8e38bd8a7412f4e11b4/docs/topics/usage-cards/PLAN.md?plain=1#L261-L263
    public static readonly TimeSpan DefaultGateWait = TimeSpan.FromSeconds(2);

    // Measured on the usage endpoint: about 8 reads in 5 minutes, then a 300 s lockout:
    // https://github.com/melodic-software/claude-code-account-rotation/blob/a04e934036cf31df26fbe8e38bd8a7412f4e11b4/docs/topics/claude-subscription-rotation/PLAN.md?plain=1#L48
    public static readonly TimeSpan LockoutFloor = TimeSpan.FromSeconds(300);

    public static readonly TimeSpan Spacing = TimeSpan.FromSeconds(1);

    public FleetPeers Peers { get; } = Calls.Peers ?? new FleetPeers();

    public TimeSpan GateWait => Gate.Wait ?? DefaultGateWait;

    public CiSpareRules SpareRules => CiSpareRules.From(Peers.RuntimeConfig?.CiAutomation ?? new CiAutomationOptions());

    public string FolderName(string folderPath) =>
        SessionFamilyStore.SlotKey(Files.Profiles.ProfilesRoot, folderPath);

    public RefreshOutcome Outcome(RefreshOutcomeKind kind, string message, DateTimeOffset? retryAt = null) =>
        new(kind, message, retryAt, Calls.Clock.GetUtcNow());

    public GatedRefresh Refused(RefreshOutcomeKind kind, string message) =>
        new(Outcome(kind, message), Pair: null);

    public RefreshOutcome LockedOut()
    {
        DateTimeOffset now = Calls.Clock.GetUtcNow();
        DateTimeOffset until = Records.State.LockedUntil(now) ?? now;
        return Outcome(RefreshOutcomeKind.RateLimited, RefreshMessages.RateLimited(until - now), until);
    }

    public RefreshOutcome BudgetRefused(AccountEmail account)
    {
        DateTimeOffset now = Calls.Clock.GetUtcNow();
        TimeSpan? wait = Records.Budget.GapRemaining(account) ?? Records.Budget.LockedOutFor(account);
        string message = Records.State.LatestFor(account) is { Source: QuotaSource.OnDemandRefresh or QuotaSource.Cached } latest
            ? RefreshMessages.ReadRecently(now - latest.CapturedAt)
            : RefreshMessages.BudgetSpent;
        return Outcome(RefreshOutcomeKind.BudgetRefused, message, wait is TimeSpan remaining ? now + remaining : null);
    }

    public DateTimeOffset? LastReadAt(AccountEmail account) =>
        Records.State.LatestFor(account) is { Source: QuotaSource.OnDemandRefresh or QuotaSource.Cached } snapshot
            ? snapshot.CapturedAt
            : null;

    public static TimeSpan Lockout(TimeSpan? retryAfter)
    {
        if (retryAfter is not TimeSpan wait || wait <= TimeSpan.Zero)
        {
            return LockoutFloor;
        }

        return wait > AnthropicEndpoints.MaximumRetryAfter
            ? AnthropicEndpoints.MaximumRetryAfter
            : wait;
    }

    public async Task PaceReadAsync(AccountEmail account, bool releaseOnCancel, CancellationToken stopping)
    {
        try
        {
            await Calls.Pace(Spacing, stopping);
        }
        catch (OperationCanceledException) when (releaseOnCancel)
        {
            Records.Budget.Release(account);
            throw;
        }
    }

    public LiveUsageSeat LiveSeatOf(AccountEmail email, CredentialPair pair) => new(email, pair.AccessToken, LiveAccountAsync);

    public async Task<AccountEmail?> LiveAccountAsync(CancellationToken cancellationToken) =>
        (await Files.StateFile.ReadAccountBlockAsync(cancellationToken))?.Email;

    public async Task<RefreshTokenFingerprint?> LiveFingerprintAsync(CancellationToken stopping) =>
        (await Files.Pairs.TryReadLiveAsync(stopping))?.Fingerprint;

    public Task<WindowsHold> ResolveWindowsHoldAsync(
        OAuthAccountBlock? liveAccount,
        RefreshTokenFingerprint? liveFingerprint,
        CancellationToken cancellationToken) =>
        new WindowsHoldResolver(Files.Profiles, Gate.LiveOwner, Files.Slots.LocalMachine).ResolveAsync(liveAccount, liveFingerprint, cancellationToken);
}

internal sealed partial class QuotaRefreshTelemetry
{
    private readonly QuotaRefreshContext _context;
    private readonly ILogger _logger;

    public QuotaRefreshTelemetry(QuotaRefreshContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _logger = context.Logger;
    }

    public void AttachSubscriptions()
    {
        if (_context.Records.EventBus is AppEventBus eventBus)
        {
            _context.Records.RosterFile.AttachEventBus(eventBus);
            _context.Records.State.AttachEventBus(eventBus);
        }

        if (_context.Records.Attribution is not null)
        {
            _context.Records.RosterFile.RegisterChangeObserver(OnRosterChangedForAttribution);
        }
    }

    public async Task NotifySnapshotObservedAsync(AccountEmail account, UsageSnapshot snapshot)
    {
        if (_context.Records.Attribution is CiLaneAttributionStore attribution)
        {
            (RosterSnapshot roster, string? problem) = await _context.Records.RosterFile.ReadWithProblemAsync(CancellationToken.None);
            if (problem is null)
            {
                await attribution.RecordUsageSnapshotAsync(account, snapshot, roster.Roster, CancellationToken.None);
            }
        }

        if (_context.Records.EventBus is AppEventBus eventBus)
        {
            DateTimeOffset now = _context.Calls.Clock.GetUtcNow();
            if (BurnOrderPlanner.IsBurnNow(snapshot.Limits, now, _context.SpareRules.Burn))
            {
                _ = eventBus.Publish(AppEventTypes.BurnNow, new JsonObject
                {
                    ["account"] = account.Value,
                });
            }

            _ = eventBus.Publish(AppEventTypes.QuotaUpdated, new JsonObject
            {
                ["account"] = account.Value,
            });
        }
    }

    public async Task RecordAlertsAsync(Roster roster, CancellationToken stopping)
    {
        RosterUsage usage = new(
            roster,
            _context.Records.State.MergedLimitsFor,
            _context.Calls.Clock.GetUtcNow(),
            _context.Records.State.DisqualifyingFailureFor);
        IReadOnlyList<UsageAlert> alerts = UsageAlerts.Evaluate(usage);
        IReadOnlyList<UsageAlert>? previous = _context.Records.State.Alerts?.Alerts;
        _context.Records.State.RecordAlerts(alerts, usage.Now);
        if (_context.Records.EventBus is AppEventBus eventBus && !AlertsEquivalent(previous, alerts))
        {
            _ = eventBus.Publish(AppEventTypes.AlertsChanged, new JsonObject
            {
                ["count"] = alerts.Count,
            });
        }

        if (_context.Records.Notifier is UsageAlertNotifier notifier)
        {
            IReadOnlyList<FleetHolder> activeHolders = await _context.Records.HolderReader.ReadActiveHoldersAsync(stopping);
            await notifier.NotifyAsync(alerts, usage, stopping, activeHolders, _context.SpareRules);
        }
    }

    public void Record(AccountEmail account, RefreshOutcome outcome, Dictionary<RefreshOutcomeKind, int> summary)
    {
        _context.Records.State.RecordOutcome(account, outcome);
        RecordOutcomeTelemetry(account, outcome);
        summary[outcome.Kind] = summary.GetValueOrDefault(outcome.Kind) + 1;
    }

    public QuotaRefreshTurn RateLimitedTurn(AccountEmail account, TimeSpan? retryAfterHeader)
    {
        TimeSpan retryAfter = QuotaRefreshContext.Lockout(retryAfterHeader);
        DateTimeOffset until = _context.Calls.Clock.GetUtcNow() + retryAfter;
        _context.Records.Budget.RecordLockout(account, retryAfter);
        _context.Records.State.UsageLockedUntil = until;
        LogRateLimited(account.Value, (int)retryAfter.TotalSeconds);
        return new QuotaRefreshTurn(
            _context.Outcome(RefreshOutcomeKind.RateLimited, RefreshMessages.RateLimited(retryAfter), until),
            EndsPass: true,
            SentRead: true);
    }

    public void LogUsageReadFailed(string account, string kind, string detail) =>
        LogReadFailed(account, kind, detail);

    private void RecordOutcomeTelemetry(AccountEmail account, RefreshOutcome outcome)
    {
        _context.Calls.Telemetry?.RecordRefreshOutcome(outcome);
        if (_context.Records.EventBus is AppEventBus eventBus
            && outcome.Kind is RefreshOutcomeKind.LoginDead or RefreshOutcomeKind.TokenRefreshFailed or RefreshOutcomeKind.ReadFailed or RefreshOutcomeKind.RateLimited)
        {
            _ = eventBus.Publish(AppEventTypes.RefreshFailed, new JsonObject
            {
                ["account"] = account.Value,
                ["reason"] = RefreshFailureReasons.ToWireCode(outcome.EffectiveFailureReason) ?? outcome.Kind.ToString(),
                ["message"] = outcome.Message,
            });
        }
    }

    private static bool AlertsEquivalent(IReadOnlyList<UsageAlert>? previous, IReadOnlyList<UsageAlert> current) =>
        previous is not null && previous.SequenceEqual(current);

    private void OnRosterChangedForAttribution(Roster before, Roster after, bool rolesChanged)
    {
        if (!rolesChanged || _context.Records.Attribution is not CiLaneAttributionStore attribution)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await attribution.HandleRoleTransitionAsync(
                    before,
                    after,
                    email => _context.Records.State.MergedFor(email)?.Merged ?? _context.Records.State.LatestFor(email),
                    CancellationToken.None);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                LogAttributionTransitionFailed(exception.GetType().Name);
            }
        }, CancellationToken.None);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "the usage host is rate limiting {Account}; no read for {Seconds} s")]
    private partial void LogRateLimited(string account, int seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the usage read for {Account} failed ({Kind}): {Detail}")]
    private partial void LogReadFailed(string account, string kind, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "could not advance CI lane attribution watermarks after role change ({Failure})")]
    private partial void LogAttributionTransitionFailed(string failure);
}
