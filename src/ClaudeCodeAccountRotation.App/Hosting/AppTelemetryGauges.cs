using System.Diagnostics.Metrics;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Hosting;

internal static class AppTelemetryGauges
{
    public static void RegisterGauges(
        this AppTelemetry telemetry,
        QuotaState quota,
        TimeProvider clock,
        CiLaneAttributionStore attribution,
        RemotePeerRegistry? remotePeers = null,
        PeerTelemetryCache? peerTelemetry = null)
    {
        ArgumentNullException.ThrowIfNull(telemetry);
        ArgumentNullException.ThrowIfNull(quota);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(attribution);

        if (!telemetry.TryBeginRegisterGauges())
        {
            return;
        }

        _ = telemetry.Meter.CreateObservableGauge<double>(
            "account_usage_weekly_percent",
            () => ObserveWeeklyUsage(telemetry, quota, clock),
            unit: "%",
            description: "Current open 7-day quota utilization percentage per account.");

        _ = telemetry.Meter.CreateObservableGauge<double>(
            "account_staleness_seconds",
            () => ObserveAccountStaleness(telemetry, quota, clock),
            unit: "s",
            description: "Age in seconds since the latest usage snapshot per account.");

        _ = telemetry.Meter.CreateObservableGauge<int>(
            "peer_online",
            () => ObservePeerOnline(remotePeers, peerTelemetry),
            description: "Whether each paired remote peer is currently online (1) or offline (0).");

        _ = telemetry.Meter.CreateObservableGauge<double>(
            "peer_sync_lag_seconds",
            () => ObservePeerSyncLag(remotePeers, peerTelemetry, clock),
            unit: "s",
            description: "Seconds elapsed since each paired remote peer last synced.");

        _ = telemetry.Meter.CreateObservableGauge<double>(
            "ci_lane_usage_delta_percent",
            () => ObserveCiLaneAttribution(attribution, clock),
            unit: "%",
            description: "7-day attributed weekly quota delta percentage per CI role.");
    }

    private static IEnumerable<Measurement<double>> ObserveWeeklyUsage(AppTelemetry telemetry, QuotaState quota, TimeProvider clock)
    {
        DateTimeOffset now = clock.GetUtcNow();
        foreach (UsageSnapshot snapshot in quota.AllLatest())
        {
            UsageLimit? weekly = OpenUsageLimits.Weekly(snapshot.Limits, now);
            if (weekly is not null)
            {
                yield return new Measurement<double>(
                    weekly.Percent,
                    new KeyValuePair<string, object?>("account", telemetry.AccountTag(snapshot.Account.Value)));
            }
        }
    }

    private static IEnumerable<Measurement<double>> ObserveAccountStaleness(AppTelemetry telemetry, QuotaState quota, TimeProvider clock)
    {
        DateTimeOffset now = clock.GetUtcNow();
        foreach (UsageSnapshot snapshot in quota.AllLatest())
        {
            double ageSeconds = Math.Max(0.0, (now - snapshot.CapturedAt).TotalSeconds);
            yield return new Measurement<double>(
                ageSeconds,
                new KeyValuePair<string, object?>("account", telemetry.AccountTag(snapshot.Account.Value)));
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
}
