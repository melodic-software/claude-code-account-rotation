using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Quota;

internal sealed record RefreshCalls(
    Func<IUsageEndpointClient> Usage,
    Func<ITokenRefreshClient> Tokens,
    Func<TimeSpan, CancellationToken, Task> Pace,
    TimeProvider Clock,
    ILiveUsageReader? LiveUsage = null,
    AppTelemetry? Telemetry = null);

internal sealed record RefreshRecords(
    RosterFile RosterFile,
    QuotaState State,
    UsageSnapshotCache Cache,
    RefreshBudget Budget,
    CiLaneAttributionStore? Attribution = null,
    UsageAlertNotifier? Notifier = null,
    FleetHolderReader? HolderReader = null,
    AppEventBus? EventBus = null);

internal sealed record RefreshGate(
    CredentialMutationGate Gate,
    ILoginSessionRunner Logins,
    IStaleIdentityRepair Repair,
    LiveOwnerRecord? LiveOwner = null,
    TimeSpan? Wait = null);

internal sealed record RefreshPeers(
    PeerRegistry? Local = null,
    IPeerTransport? Transport = null,
    RemotePeerRegistry? Remote = null,
    PeerTelemetryCache? Telemetry = null,
    FleetRuntimeConfig? RuntimeConfig = null);
