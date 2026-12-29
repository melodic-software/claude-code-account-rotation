using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Dashboard;

internal sealed record DashboardFigures(
    RateLimitsTeeFileReader Tee,
    DashboardState State,
    RosterFile RosterFile,
    LaneCatalogStore LaneCatalog,
    DashboardFleet Fleet,
    ApiKeyAutoRotator? ApiKeyAutoRotation = null,
    CiLaneAttributionStore? CiLaneAttribution = null);

internal sealed record DashboardSwitches(
    LiveDirectorySwitch Windows,
    WslSwitch Wsl,
    IClaudeCliAuthStatus AuthStatus,
    SubscriptionTierPolicy? TierPolicy = null);

internal sealed record DashboardFleet(
    ClaudeCodeAccountRotationConfiguration? Configuration = null,
    PeerTelemetryCache? PeerTelemetry = null,
    RemotePeerRegistry? RemotePeers = null,
    FleetRuntimeConfig? RuntimeConfig = null);
