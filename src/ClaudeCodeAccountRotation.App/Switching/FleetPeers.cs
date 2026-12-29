using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed record FleetPeers(
    PeerRegistry? Local = null,
    IPeerTransport? Transport = null,
    RemotePeerRegistry? Remote = null,
    PeerTelemetryCache? Telemetry = null,
    FleetRuntimeConfig? RuntimeConfig = null);
