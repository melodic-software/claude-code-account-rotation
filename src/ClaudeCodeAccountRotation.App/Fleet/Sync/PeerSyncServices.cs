using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Fleet.Sync;

internal sealed record PeerMesh(
    IPeerTransport Transport,
    RemotePeerRegistry Peers,
    FleetRuntimeConfig RuntimeConfig,
    PeerTelemetryCache Telemetry);

internal sealed record PeerSyncObservers(AppTelemetry? Telemetry = null, AppEventBus? EventBus = null);

internal sealed record PeerSyncStores(
    RosterFile RosterFile,
    QuotaState Quota,
    UsageSnapshotCache UsageCache,
    PeerSyncCursorStore Cursors,
    PeerLocalTelemetrySources LocalSources);

internal sealed record HandoffChannel(
    PeerMesh Mesh,
    IPeerCrypto Crypto,
    PeerSyncTrigger SyncTrigger,
    PeerRegistry LocalPeers);
