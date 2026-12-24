using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.AspNetCore.Http;

namespace ClaudeCodeAccountRotation.App.Observability;

internal sealed class AppTelemetry : IDisposable
{
    public const string SourceName = "ClaudeCodeAccountRotation";

    private readonly bool _hashAccountEmails;
    private readonly LocalSpanRingBuffer _spanRingBuffer;
    private readonly ActivityListener _localActivityListener;
    private readonly Lock _gaugeLock = new();
    private bool _gaugesRegistered;

    public AppTelemetry(ObservabilityOptions? options = null, LocalSpanRingBuffer? spanRingBuffer = null)
    {
        ObservabilityOptions effective = options ?? ObservabilityOptions.Default;
        _hashAccountEmails = effective.HashAccountEmailsInMetrics;
        _spanRingBuffer = spanRingBuffer ?? new LocalSpanRingBuffer();

        ActivitySource = new ActivitySource(SourceName, AppComposition.Version);
        Meter = new Meter(SourceName, AppComposition.Version);
        _localActivityListener = new ActivityListener
        {
            ShouldListenTo = static source =>
                string.Equals(source.Name, SourceName, StringComparison.Ordinal)
                || string.Equals(source.Name, "Microsoft.AspNetCore", StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => _spanRingBuffer.Record(activity),
        };
        ActivitySource.AddActivityListener(_localActivityListener);

        SwitchDurationMs = Meter.CreateHistogram<double>(
            "switch_duration_ms",
            unit: "ms",
            description: "Duration of local, WSL, and remote account switch operations.");
        RefreshAttemptsTotal = Meter.CreateCounter<long>(
            "refresh_attempts_total",
            description: "Total account quota refresh attempts.");
        RefreshFailuresTotal = Meter.CreateCounter<long>(
            "refresh_failures_total",
            description: "Total quota refresh failures partitioned by canonical reason.");
        Http429LockoutsTotal = Meter.CreateCounter<long>(
            "http_429_lockouts_total",
            description: "Total HTTP 429 lockout events observed from upstream hosts.");
        CiRotationsTotal = Meter.CreateCounter<long>(
            "ci_rotations_total",
            description: "Total CI role secret rotations executed.");
        GhRequeuedRunsTotal = Meter.CreateCounter<long>(
            "gh_requeued_runs_total",
            description: "Total GitHub Actions workflow runs requeued after CI rotation.");
        StopFailuresTotal = Meter.CreateCounter<long>(
            "stop_failures_total",
            description: "Total Claude Code StopFailure hook notifications received.");
    }

    public ActivitySource ActivitySource { get; }

    public Meter Meter { get; }

    public LocalSpanRingBuffer SpanRingBuffer => _spanRingBuffer;

    public Histogram<double> SwitchDurationMs { get; }

    public Counter<long> RefreshAttemptsTotal { get; }

    public Counter<long> RefreshFailuresTotal { get; }

    public Counter<long> Http429LockoutsTotal { get; }

    public Counter<long> CiRotationsTotal { get; }

    public Counter<long> GhRequeuedRunsTotal { get; }

    public Counter<long> StopFailuresTotal { get; }

    public bool HashAccountEmailsInMetrics => _hashAccountEmails;

    public string AccountTag(string email) => FormatAccountTag(email, _hashAccountEmails);

    public static string FormatAccountTag(string email, bool hashAccountEmails)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        string normalized = email.Trim().ToLowerInvariant();
        if (!hashAccountEmails)
        {
            return normalized;
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "sha256:" + Convert.ToHexStringLower(hash)[..16];
    }

    public Activity? StartActivity(string name, ActivityKind kind = ActivityKind.Internal) =>
        ActivitySource.StartActivity(name, kind);

    public Activity? StartActivityFromRequest(HttpContext context, string name, ActivityKind kind = ActivityKind.Server)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Request.Headers.TryGetValue("traceparent", out Microsoft.Extensions.Primitives.StringValues traceParent)
            && traceParent.Count > 0
            && ActivityContext.TryParse(traceParent.ToString(), context.Request.Headers["tracestate"].ToString(), out ActivityContext parentContext))
        {
            return ActivitySource.StartActivity(name, kind, parentContext);
        }

        return ActivitySource.StartActivity(name, kind);
    }

    public static void InjectTraceParent(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Activity? current = Activity.Current;
        if (current is null || string.IsNullOrEmpty(current.Id))
        {
            return;
        }

        if (!request.Headers.Contains("traceparent"))
        {
            request.Headers.TryAddWithoutValidation("traceparent", current.Id);
        }

        if (!string.IsNullOrEmpty(current.TraceStateString) && !request.Headers.Contains("tracestate"))
        {
            request.Headers.TryAddWithoutValidation("tracestate", current.TraceStateString);
        }
    }

    public void RecordSwitch(string side, bool succeeded, double elapsedMs, string? refusal = null)
    {
        TagList tags = new()
        {
            { "side", side },
            { "outcome", succeeded ? "ok" : (refusal ?? "failed") },
        };
        SwitchDurationMs.Record(elapsedMs, tags);
    }

    public void RecordRefreshOutcome(RefreshOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        RefreshAttemptsTotal.Add(1, new KeyValuePair<string, object?>("kind", outcome.Kind.ToString()));
        if (outcome.Kind == RefreshOutcomeKind.RateLimited)
        {
            Http429LockoutsTotal.Add(1);
        }

        if (outcome.Kind != RefreshOutcomeKind.Read)
        {
            string reason = RefreshFailureReasons.ToWireCode(outcome.EffectiveFailureReason) ?? outcome.Kind.ToString();
            RefreshFailuresTotal.Add(1, new KeyValuePair<string, object?>("reason", reason));
        }
    }

    public void RecordCiRotation(string trigger, string role, int count = 1) =>
        CiRotationsTotal.Add(
            count,
            new KeyValuePair<string, object?>("trigger", trigger),
            new KeyValuePair<string, object?>("role", role));

    public void RecordGhRequeuedRuns(int count, string repository)
    {
        if (count <= 0)
        {
            return;
        }

        GhRequeuedRunsTotal.Add(count, new KeyValuePair<string, object?>("repository", repository));
    }

    public void RecordStopFailure(string errorType) =>
        StopFailuresTotal.Add(1, new KeyValuePair<string, object?>("error_type", string.IsNullOrWhiteSpace(errorType) ? "unknown" : errorType));

    public void RegisterGauges(
        QuotaState quota,
        TimeProvider clock,
        CiLaneAttributionStore attribution,
        RemotePeerRegistry? remotePeers = null,
        PeerTelemetryCache? peerTelemetry = null)
    {
        ArgumentNullException.ThrowIfNull(quota);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(attribution);

        lock (_gaugeLock)
        {
            if (_gaugesRegistered)
            {
                return;
            }

            _gaugesRegistered = true;
        }

        _ = Meter.CreateObservableGauge<double>(
            "account_usage_weekly_percent",
            () => ObserveWeeklyUsage(quota, clock),
            unit: "%",
            description: "Current open 7-day quota utilization percentage per account.");

        _ = Meter.CreateObservableGauge<double>(
            "account_staleness_seconds",
            () => ObserveAccountStaleness(quota, clock),
            unit: "s",
            description: "Age in seconds since the latest usage snapshot per account.");

        _ = Meter.CreateObservableGauge<int>(
            "peer_online",
            () => ObservePeerOnline(remotePeers, peerTelemetry),
            description: "Whether each paired remote peer is currently online (1) or offline (0).");

        _ = Meter.CreateObservableGauge<double>(
            "peer_sync_lag_seconds",
            () => ObservePeerSyncLag(remotePeers, peerTelemetry, clock),
            unit: "s",
            description: "Seconds elapsed since each paired remote peer last synced.");

        _ = Meter.CreateObservableGauge<double>(
            "ci_lane_usage_delta_percent",
            () => ObserveCiLaneAttribution(attribution, clock),
            unit: "%",
            description: "7-day attributed weekly quota delta percentage per CI role.");
    }

    private IEnumerable<Measurement<double>> ObserveWeeklyUsage(QuotaState quota, TimeProvider clock)
    {
        DateTimeOffset now = clock.GetUtcNow();
        foreach (UsageSnapshot snapshot in quota.AllLatest())
        {
            UsageLimit? weekly = snapshot.Limits.FirstOrDefault(limit => limit.Kind == LimitKind.WeeklyAll && !limit.HasResetBy(now));
            if (weekly is not null)
            {
                yield return new Measurement<double>(
                    weekly.Percent,
                    new KeyValuePair<string, object?>("account", AccountTag(snapshot.Account.Value)));
            }
        }
    }

    private IEnumerable<Measurement<double>> ObserveAccountStaleness(QuotaState quota, TimeProvider clock)
    {
        DateTimeOffset now = clock.GetUtcNow();
        foreach (UsageSnapshot snapshot in quota.AllLatest())
        {
            double ageSeconds = Math.Max(0.0, (now - snapshot.CapturedAt).TotalSeconds);
            yield return new Measurement<double>(
                ageSeconds,
                new KeyValuePair<string, object?>("account", AccountTag(snapshot.Account.Value)));
        }
    }

    private static IEnumerable<Measurement<int>> ObservePeerOnline(RemotePeerRegistry? remotePeers, PeerTelemetryCache? peerTelemetry)
    {
        if (remotePeers is null || peerTelemetry is null)
        {
            yield break;
        }

        foreach (MachineId machine in remotePeers.All.Select(static peer => peer.Machine))
        {
            PeerTelemetrySnapshot? snapshot = peerTelemetry.TryGet(machine);
            int online = snapshot is { Online: true } ? 1 : 0;
            yield return new Measurement<int>(
                online,
                new KeyValuePair<string, object?>("peer", machine.Value));
        }
    }

    private static IEnumerable<Measurement<double>> ObservePeerSyncLag(
        RemotePeerRegistry? remotePeers,
        PeerTelemetryCache? peerTelemetry,
        TimeProvider clock)
    {
        if (remotePeers is null || peerTelemetry is null)
        {
            yield break;
        }

        DateTimeOffset now = clock.GetUtcNow();
        foreach (MachineId machine in remotePeers.All.Select(static peer => peer.Machine))
        {
            PeerTelemetrySnapshot? snapshot = peerTelemetry.TryGet(machine);
            if (snapshot?.LastSyncedAt is DateTimeOffset syncedAt)
            {
                double lag = Math.Max(0.0, (now - syncedAt).TotalSeconds);
                yield return new Measurement<double>(
                    lag,
                    new KeyValuePair<string, object?>("peer", machine.Value));
            }
        }
    }

    private static IEnumerable<Measurement<double>> ObserveCiLaneAttribution(CiLaneAttributionStore attribution, TimeProvider clock)
    {
        IReadOnlyList<CiLaneAttributionSummary> summary;
        try
        {
            summary = attribution.GetSummary(TimeSpan.FromDays(7), clock.GetUtcNow());
        }
        catch (ObjectDisposedException)
        {
            yield break;
        }

        foreach (CiLaneAttributionSummary entry in summary)
        {
            yield return new Measurement<double>(
                entry.DeltaPercent,
                new KeyValuePair<string, object?>("role", entry.Role));
        }
    }

    public void Dispose()
    {
        _localActivityListener.Dispose();
        ActivitySource.Dispose();
        Meter.Dispose();
    }
}
