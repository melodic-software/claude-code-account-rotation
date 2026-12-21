using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Dashboard;

internal sealed partial class DashboardAssembler
{
    private FleetDashboardSnapshot ReadFleetDashboardSnapshot()
    {
        string localMachineId = (fleetRuntimeConfig?.Machine ?? configuration?.Machine ?? MachineConfiguration.Default).Id.Value;
        string fallbackLabel = string.IsNullOrWhiteSpace(configuration?.Machine?.Label)
            ? "Desktop"
            : configuration.Machine.Label;
        string localMachineLabel = fleetRuntimeConfig is not null
            ? fleetRuntimeConfig.DashboardMachineLabel
            : fallbackLabel;
        bool syncPaused = fleetRuntimeConfig?.SyncPaused ?? configuration?.Machine?.SyncPaused ?? false;

        List<RemotePeerDashboardView> remotePeers = [];
        List<(RemotePeerConfiguration Config, PeerTelemetrySnapshot? Telemetry)> peerEntries = [];

        if (remotePeerRegistry is not null)
        {
            foreach (RemotePeerConfiguration peer in remotePeerRegistry.All.OrderBy(static p => p.Machine.Value, StringComparer.Ordinal))
            {
                PeerTelemetrySnapshot? telemetry = peerTelemetryCache?.TryGet(peer.Machine);
                peerEntries.Add((peer, telemetry));
                remotePeers.Add(BuildRemotePeerView(peer, telemetry));
            }
        }
        else if (peerTelemetryCache is not null)
        {
            foreach (PeerTelemetrySnapshot telemetry in peerTelemetryCache.SnapshotAll())
            {
                bool drift = !string.IsNullOrWhiteSpace(telemetry.AppVersion)
                    && !string.Equals(telemetry.AppVersion, AppComposition.Version, StringComparison.Ordinal);
                remotePeers.Add(new RemotePeerDashboardView(
                    telemetry.MachineId.Value,
                    telemetry.Label,
                    telemetry.Online,
                    Paused: false,
                    telemetry.LastSeenAt,
                    telemetry.LastSyncedAt,
                    telemetry.LastSyncError,
                    telemetry.AppVersion,
                    drift,
                    [.. telemetry.Sides.Select(side => new RemotePeerSideView(side.Side, telemetry.Online && side.Online, side.LiveAccount, side.Detail))]));
            }
        }

        return new FleetDashboardSnapshot(localMachineId, localMachineLabel, syncPaused, remotePeers, peerEntries);
    }

    private static AccountCardView EnrichCardWithFleet(
        AccountCardView card,
        AccountEmail email,
        IReadOnlyList<WslSideState> localSides,
        FleetDashboardSnapshot fleet,
        bool cliLoggedOut,
        bool slotsEnabled)
    {
        List<AccountHolderView> holders = [];
        string localNativeSide = PeerV2ImportHandler.LocalSideName.Value;

        if (card.IsLive)
        {
            holders.Add(new AccountHolderView(
                fleet.LocalMachineId,
                fleet.LocalMachineLabel,
                localNativeSide,
                IsLocal: true,
                Online: true));
        }

        foreach (WslSideState side in localSides)
        {
            if (side.LiveAccount == email)
            {
                holders.Add(new AccountHolderView(
                    fleet.LocalMachineId,
                    fleet.LocalMachineLabel,
                    side.Side.Value,
                    IsLocal: true,
                    Online: side.Online));
            }
        }

        List<string> peerLoggedIn = [];
        List<string> peerStoredSecrets = [];
        string? pullAvailableFrom = null;

        foreach ((RemotePeerConfiguration peer, PeerTelemetrySnapshot? telemetry) in fleet.PeerEntries)
        {
            if (telemetry is null)
            {
                continue;
            }

            foreach (PeerSideTelemetry side in telemetry.Sides.Where(side =>
                !string.IsNullOrWhiteSpace(side.LiveAccount)
                && string.Equals(side.LiveAccount, email.Value, StringComparison.OrdinalIgnoreCase)))
            {
                holders.Add(new AccountHolderView(
                    peer.Machine.Value,
                    peer.Label,
                    side.Side,
                    IsLocal: false,
                    Online: telemetry.Online && side.Online));
            }

            if (telemetry.LoggedInAccounts.Any(account => string.Equals(account, email.Value, StringComparison.OrdinalIgnoreCase)))
            {
                peerLoggedIn.Add(peer.Label);
            }

            if (telemetry.StoredSecretAccounts.Any(secret =>
                string.Equals(secret.Email, email.Value, StringComparison.OrdinalIgnoreCase)
                && (secret.HasConsoleApiKey || secret.HasAdminKey || secret.HasCiToken)))
            {
                peerStoredSecrets.Add(peer.Label);
            }

            if (pullAvailableFrom is null
                && !fleet.SyncPaused
                && !peer.Paused
                && telemetry.Online
                && PeerScopePolicy.CanPullParkedFamily(peer.Policy.Scope)
                && telemetry.ParkedPullableAccounts is not null
                && telemetry.ParkedPullableAccounts.Any(account => string.Equals(account, email.Value, StringComparison.OrdinalIgnoreCase)))
            {
                pullAvailableFrom = peer.Label;
            }
        }

        bool canPullForSwitch = pullAvailableFrom is not null
            && !cliLoggedOut
            && card.Roster is not null
            && !card.HeldAway
            && card.CliLoggedOut is null
            && !card.LoginDead
            && !card.LoginPaused
            && (!card.HasCredentials || card.ParkedSessionCount == 0)
            && !string.Equals(card.Slot, "in-transit", StringComparison.Ordinal);

        bool canSwitchHere = card.CanSwitchHere || (canPullForSwitch && !card.IsLive);
        IReadOnlyList<string>? offeredTo = canPullForSwitch && slotsEnabled
            ? [.. (card.OfferedTo ?? [])
                .Concat(localSides
                    .Where(side => side.Online && side.LiveAccount != email)
                    .Select(static side => side.Side.Value))
                .Distinct(StringComparer.OrdinalIgnoreCase)]
            : card.OfferedTo;

        return card with
        {
            CanSwitchHere = canSwitchHere,
            OfferedTo = offeredTo,
            Holders = holders,
            PeerLoggedInMachines = peerLoggedIn,
            PeerStoredSecrets = peerStoredSecrets,
            PeerPullAvailableFrom = canPullForSwitch ? pullAvailableFrom : null,
        };
    }

    private static RemotePeerDashboardView BuildRemotePeerView(
        RemotePeerConfiguration peer,
        PeerTelemetrySnapshot? telemetry)
    {
        bool drift = !string.IsNullOrWhiteSpace(telemetry?.AppVersion)
            && !string.Equals(telemetry.AppVersion, AppComposition.Version, StringComparison.Ordinal);

        List<RemotePeerSideView> sides = telemetry is not null
            ? [.. telemetry.Sides.Select(side => new RemotePeerSideView(side.Side, telemetry.Online && side.Online, side.LiveAccount, side.Detail))]
            : [.. peer.Policy.Sides.Select(static side => new RemotePeerSideView(side.Value, Online: false, LiveAccount: null, Detail: "not synced yet"))];

        return new RemotePeerDashboardView(
            peer.Machine.Value,
            peer.Label,
            telemetry?.Online == true,
            peer.Paused,
            telemetry?.LastSeenAt,
            telemetry?.LastSyncedAt,
            telemetry?.LastSyncError,
            telemetry?.AppVersion,
            drift,
            sides,
            CanRemoteSwitch: peer.Policy.Scope == PeerScope.FullOperator);
    }

    private sealed record FleetDashboardSnapshot(
        string LocalMachineId,
        string LocalMachineLabel,
        bool SyncPaused,
        IReadOnlyList<RemotePeerDashboardView> RemotePeers,
        IReadOnlyList<(RemotePeerConfiguration Config, PeerTelemetrySnapshot? Telemetry)> PeerEntries);
}
