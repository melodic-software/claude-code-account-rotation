using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using ClaudeCodeAccountRotation.Core.Configuration;
using Microsoft.AspNetCore.Http;

namespace ClaudeCodeAccountRotation.App.Observability;

internal sealed class AppTelemetry : IDisposable
{
    public const string SourceName = "ClaudeCodeAccountRotation";

    private readonly bool _hashAccountEmails;
    private readonly ActivityListener _localActivityListener;
    private readonly Lock _gaugeLock = new();
    private bool _gaugesRegistered;

    public AppTelemetry(ObservabilityOptions? options = null, LocalSpanRingBuffer? spanRingBuffer = null)
    {
        ObservabilityOptions effective = options ?? ObservabilityOptions.Default;
        _hashAccountEmails = effective.HashAccountEmailsInMetrics;

        ActivitySource = new ActivitySource(SourceName, AppVersion.Current);
        Meter = new Meter(SourceName, AppVersion.Current);
        _localActivityListener = CreateListener((spanRingBuffer ?? new LocalSpanRingBuffer()).Record, this);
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
    }

    public ActivitySource ActivitySource { get; }

    public Meter Meter { get; }

    public Histogram<double> SwitchDurationMs { get; }

    public Counter<long> RefreshAttemptsTotal { get; }

    public Counter<long> RefreshFailuresTotal { get; }

    public Counter<long> Http429LockoutsTotal { get; }

    public Counter<long> CiRotationsTotal { get; }

    public Counter<long> GhRequeuedRunsTotal { get; }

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

    public void RecordRefreshAttempt(string kind, bool isRateLimited, string? failureReason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        RefreshAttemptsTotal.Add(1, new KeyValuePair<string, object?>("kind", kind));
        if (isRateLimited)
        {
            Http429LockoutsTotal.Add(1);
        }

        if (failureReason is not null)
        {
            RefreshFailuresTotal.Add(1, new KeyValuePair<string, object?>("reason", failureReason));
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

    internal bool TryBeginRegisterGauges()
    {
        lock (_gaugeLock)
        {
            if (_gaugesRegistered)
            {
                return false;
            }

            _gaugesRegistered = true;
            return true;
        }
    }

    internal void OwnRequest(Activity request) => request.SetCustomProperty(SourceName, ActivitySource);

    internal static ActivityListener CreateListener(Action<Activity> onStopped, AppTelemetry? owner = null) => new()
    {
        ShouldListenTo = source =>
            (owner is null ? string.Equals(source.Name, SourceName, StringComparison.Ordinal) : source == owner.ActivitySource)
            || string.Equals(source.Name, "Microsoft.AspNetCore", StringComparison.Ordinal),
        Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
        ActivityStopped = activity =>
        {
            if (owner is null || activity.GetCustomProperty(SourceName) is not ActivitySource source || source == owner.ActivitySource)
            {
                onStopped(activity);
            }
        },
    };

    public void Dispose()
    {
        _localActivityListener.Dispose();
        ActivitySource.Dispose();
        Meter.Dispose();
    }
}
