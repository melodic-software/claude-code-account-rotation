using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Quota;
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
        string localMachineLabel = fleetRuntimeConfig is not null
            ? fleetRuntimeConfig.DashboardMachineLabel
            : FleetRuntimeConfig.ResolveDisplayLabel(configuration?.Machine?.Label);
        bool syncPaused = fleetRuntimeConfig?.SyncPaused ?? configuration?.Machine?.SyncPaused ?? false;

        List<RemotePeerDashboardView> remotePeers = [];
        List<(RemotePeerConfiguration? Config, PeerTelemetrySnapshot? Telemetry, RemotePeerDashboardView View)> peerEntries = [];

        if (remotePeerRegistry is not null)
        {
            foreach (RemotePeerConfiguration peer in remotePeerRegistry.All.OrderBy(static p => p.Machine.Value, StringComparer.Ordinal))
            {
                PeerTelemetrySnapshot? telemetry = peerTelemetryCache?.TryGet(peer.Machine);
                RemotePeerDashboardView view = BuildRemotePeerView(peer, telemetry);
                peerEntries.Add((peer, telemetry, view));
                remotePeers.Add(view);
            }
        }
        else if (peerTelemetryCache is not null)
        {
            foreach (PeerTelemetrySnapshot telemetry in peerTelemetryCache.SnapshotAll())
            {
                bool drift = !string.IsNullOrWhiteSpace(telemetry.AppVersion)
                    && !string.Equals(telemetry.AppVersion, AppComposition.Version, StringComparison.Ordinal);
                RemotePeerDashboardView view = new(
                    telemetry.MachineId.Value,
                    telemetry.Label,
                    telemetry.Online,
                    Paused: false,
                    telemetry.LastSeenAt,
                    telemetry.LastSyncedAt,
                    telemetry.LastSyncError,
                    telemetry.AppVersion,
                    drift,
                    [.. telemetry.Sides.Select(side => new RemotePeerSideView(
                        side.Side,
                        telemetry.Online && side.Online,
                        side.LiveAccount,
                        side.Detail,
                        side.EffectiveCanRelease))]);
                peerEntries.Add((null, telemetry, view));
                remotePeers.Add(view);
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
        bool slotsEnabled,
        bool hasUsableParkedFamily)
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

        List<string> activeHolders = [.. card.ActiveHolders ?? []];
        List<string> peerLoggedIn = [];
        List<string> peerStoredSecrets = [];
        string? pullAvailableFrom = null;

        foreach ((RemotePeerConfiguration? peer, PeerTelemetrySnapshot? telemetry, _) in fleet.PeerEntries)
        {
            if (telemetry is null)
            {
                continue;
            }

            MachineId peerMachine = peer?.Machine ?? telemetry.MachineId;
            string peerLabel = peer?.Label ?? telemetry.Label;
            bool peerPaused = peer?.Paused == true;

            foreach (PeerSideTelemetry side in telemetry.Sides.Where(side =>
                !string.IsNullOrWhiteSpace(side.LiveAccount)
                && string.Equals(side.LiveAccount, email.Value, StringComparison.OrdinalIgnoreCase)))
            {
                bool remoteOnline = telemetry.Online && !peerPaused && side.Online;
                holders.Add(new AccountHolderView(
                    peerMachine.Value,
                    peerLabel,
                    side.Side,
                    IsLocal: false,
                    Online: remoteOnline));

                if (remoteOnline)
                {
                    string remoteHolderLabel = FormatRemoteHolderDisplayLabel(peerLabel, new SideName(side.Side));
                    if (!activeHolders.Contains(remoteHolderLabel, StringComparer.OrdinalIgnoreCase))
                    {
                        activeHolders.Add(remoteHolderLabel);
                    }
                }
            }

            if (telemetry.LoggedInAccounts.Any(account => string.Equals(account, email.Value, StringComparison.OrdinalIgnoreCase)))
            {
                peerLoggedIn.Add(peerLabel);
            }

            if (telemetry.StoredSecretAccounts.Any(secret =>
                string.Equals(secret.Email, email.Value, StringComparison.OrdinalIgnoreCase)
                && (secret.HasConsoleApiKey || secret.HasAdminKey || secret.HasCiToken)))
            {
                peerStoredSecrets.Add(peerLabel);
            }

            if (pullAvailableFrom is null
                && peer is not null
                && !fleet.SyncPaused
                && !peer.Paused
                && telemetry.Online
                && PeerScopePolicy.CanPullParkedFamily(peer.Policy.Scope)
                && telemetry.ParkedPullableAccounts is not null
                && telemetry.ParkedPullableAccounts.Any(account => string.Equals(account, email.Value, StringComparison.OrdinalIgnoreCase)))
            {
                pullAvailableFrom = peerLabel;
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

        List<RemoteSwitchTargetView> remoteTargets = BuildRemoteSwitchTargets(card, email, fleet, cliLoggedOut, hasUsableParkedFamily);

        return card with
        {
            CanSwitchHere = canSwitchHere,
            OfferedTo = offeredTo,
            ActiveHolders = activeHolders,
            IsMultiActive = holders.Count(static h => h.Online) >= 2 || activeHolders.Count >= 2,
            Holders = holders,
            PeerLoggedInMachines = peerLoggedIn,
            PeerStoredSecrets = peerStoredSecrets,
            PeerPullAvailableFrom = canPullForSwitch ? pullAvailableFrom : null,
            RemoteTargets = remoteTargets,
        };
    }

    private static List<RemoteSwitchTargetView> BuildRemoteSwitchTargets(
        AccountCardView card,
        AccountEmail email,
        FleetDashboardSnapshot fleet,
        bool cliLoggedOut,
        bool hasUsableParkedFamily)
    {
        List<RemoteSwitchTargetView> targets = [];
        foreach ((RemotePeerConfiguration? peer, PeerTelemetrySnapshot? telemetry, RemotePeerDashboardView peerView) in fleet.PeerEntries)
        {
            if (peer is null)
            {
                continue;
            }

            bool peerOnline = telemetry?.Online == true;
            bool parkedOnPeer = peer.Policy.Scope == PeerScope.FullOperator
                && telemetry?.ParkedPullableAccounts?.Any(account =>
                    string.Equals(account, email.Value, StringComparison.OrdinalIgnoreCase)) == true;

            foreach (RemotePeerSideView side in peerView.Sides)
            {
                bool isActiveOnSide = !string.IsNullOrWhiteSpace(side.LiveAccount)
                    && string.Equals(side.LiveAccount, email.Value, StringComparison.OrdinalIgnoreCase);
                bool sideOnline = peerOnline && side.Online;
                bool sideAuthorized = peer.Policy.IsOutboundSideAuthorized(
                    new SideName(side.Side),
                    telemetry?.Sides.Select(static reported => reported.Side));
                bool peerWritable = peerOnline
                    && sideOnline
                    && !fleet.SyncPaused
                    && !peer.Paused
                    && peer.Policy.Scope != PeerScope.ReadOnlyTelemetry;

                if (isActiveOnSide)
                {
                    targets.Add(new RemoteSwitchTargetView(
                        peer.Machine.Value,
                        peer.Label,
                        side.Side,
                        State: "active",
                        CanSwitch: false,
                        CanRelease: peerWritable && sideAuthorized && peer.Policy.Scope == PeerScope.FullOperator && side.CanRelease,
                        Reason: null));
                }
                else if (!peerOnline)
                {
                    targets.Add(DisabledRemoteTarget(peer, side, peer.Label + " is offline"));
                }
                else if (!sideOnline)
                {
                    targets.Add(DisabledRemoteTarget(peer, side, side.Side + " on " + peer.Label + " is offline"));
                }
                else if (fleet.SyncPaused || peer.Paused)
                {
                    targets.Add(DisabledRemoteTarget(peer, side, "Sync is paused"));
                }
                else if (peer.Policy.Scope == PeerScope.ReadOnlyTelemetry)
                {
                    targets.Add(DisabledRemoteTarget(peer, side, peer.Label + " is read-only"));
                }
                else if (!sideAuthorized)
                {
                    targets.Add(DisabledRemoteTarget(peer, side, side.Side + " on " + peer.Label + " is not authorized"));
                }
                else if (LocalCardBlocksRemoteSwitch(card, cliLoggedOut) is string blockReason)
                {
                    targets.Add(DisabledRemoteTarget(peer, side, blockReason));
                }
                else if (parkedOnPeer)
                {
                    targets.Add(new RemoteSwitchTargetView(
                        peer.Machine.Value,
                        peer.Label,
                        side.Side,
                        State: "local",
                        CanSwitch: true,
                        CanRelease: false,
                        Reason: "Parked on " + peer.Label));
                }
                else if (hasUsableParkedFamily && !card.LoginPaused)
                {
                    targets.Add(new RemoteSwitchTargetView(
                        peer.Machine.Value,
                        peer.Label,
                        side.Side,
                        State: "handoff",
                        CanSwitch: true,
                        CanRelease: false,
                        Reason: "Hands off a parked session from this machine"));
                }
                else
                {
                    targets.Add(new RemoteSwitchTargetView(
                        peer.Machine.Value,
                        peer.Label,
                        side.Side,
                        State: "needs-session",
                        CanSwitch: false,
                        CanRelease: false,
                        Reason: "No free parked session on " + peer.Label + " or this machine"));
                }
            }
        }

        return targets;
    }

    private static RemoteSwitchTargetView DisabledRemoteTarget(
        RemotePeerConfiguration peer,
        RemotePeerSideView side,
        string reason) => new(
        peer.Machine.Value,
        peer.Label,
        side.Side,
        State: "disabled",
        CanSwitch: false,
        CanRelease: false,
        Reason: reason);

    private static string? LocalCardBlocksRemoteSwitch(AccountCardView card, bool cliLoggedOut)
    {
        if (cliLoggedOut || card.CliLoggedOut is not null)
        {
            return "The CLI is logged out; log in again before switching";
        }

        if (card.Roster is null)
        {
            return "Adopt this account to the roster before switching";
        }

        if (card.LoginDead)
        {
            return "This account's login has expired; log in again";
        }

        if (string.Equals(card.Slot, "in-transit", StringComparison.Ordinal))
        {
            return "A hand-off is in flight for this account";
        }

        return null;
    }

    private static bool IsRemoteHolder(HolderRecord? record, FleetDashboardSnapshot fleet) =>
        record?.Machine is MachineId machine
        && !string.Equals(machine.Value, fleet.LocalMachineId, StringComparison.OrdinalIgnoreCase);

    private static (string Label, bool Online) ResolveRemoteHolder(HolderRecord record, FleetDashboardSnapshot fleet)
    {
        string machineId = record.Machine!.Value.Value;
        RemotePeerDashboardView? peerView = fleet.RemotePeers.FirstOrDefault(
            peer => string.Equals(peer.MachineId, machineId, StringComparison.OrdinalIgnoreCase));
        string machineLabel = peerView?.Label ?? machineId;
        string display = FormatRemoteHolderDisplayLabel(machineLabel, record.Side);
        bool online = peerView is { Online: true }
            && peerView.Sides.Any(side =>
                string.Equals(side.Side, record.Side.Value, StringComparison.OrdinalIgnoreCase) && side.Online);
        return (display, online);
    }

    private static string FormatRemoteHolderDisplayLabel(string machineLabel, SideName side) =>
        machineLabel + " \u00B7 " + SessionFamilyStore.HolderDisplayLabel(side);

    private static string FormatHolderDisplayLabel(HolderRecord record, FleetDashboardSnapshot fleet) =>
        IsRemoteHolder(record, fleet)
            ? ResolveRemoteHolder(record, fleet).Label
            : SessionFamilyStore.HolderDisplayLabel(record.Side);

    private static RefreshStateView ApplyRemoteHolderRefreshNote(
        RefreshStateView refresh,
        HolderRecord? holderRecord,
        FleetDashboardSnapshot fleet)
    {
        if (holderRecord is not null
            && IsRemoteHolder(holderRecord, fleet)
            && string.Equals(refresh.State, Kebab(RefreshOutcomeKind.HeldElsewhere), StringComparison.Ordinal)
            && string.Equals(refresh.Message, RefreshMessages.HeldElsewhere, StringComparison.Ordinal))
        {
            (string remoteLabel, _) = ResolveRemoteHolder(holderRecord, fleet);
            return refresh with { Message = "in use by " + remoteLabel };
        }

        return refresh;
    }

    /// <summary>
    /// The side a slot's pair has gone to, as that side last answered, or null
    /// when the slot names none, is held by a remote machine, or none is configured.
    /// </summary>
    private static WslSideState? Holder(SlotSnapshot? slot, IReadOnlyList<WslSideState> sides, FleetDashboardSnapshot fleet)
    {
        if (slot?.Record is HolderRecord record)
        {
            return IsRemoteHolder(record, fleet)
                ? null
                : sides.FirstOrDefault(side => side.Side == record.Side);
        }

        return sides.Count == 1 ? sides[0] : null;
    }

    /// <summary>
    /// The side or remote target a slot's pair is with, named: remote peer label
    /// plus side display label when held on another machine, else the local side.
    /// </summary>
    private static string Named(SlotSnapshot? slot, WslSideState? holder, FleetDashboardSnapshot fleet)
    {
        if (slot?.Record is HolderRecord record && IsRemoteHolder(record, fleet))
        {
            return ResolveRemoteHolder(record, fleet).Label;
        }

        return slot?.Record?.Side.Value ?? holder?.Side.Value ?? PeerV2ImportHandler.LocalSideName.Value;
    }

    /// <summary>
    /// One account's chip, or null when there is nothing for it to add.
    /// </summary>
    private static string? Chip(SlotSnapshot? slot, WslSideState? holder, FleetDashboardSnapshot fleet)
    {
        if (slot?.Record is HolderRecord record && IsRemoteHolder(record, fleet))
        {
            (string remoteLabel, bool remoteOnline) = ResolveRemoteHolder(record, fleet);
            return slot.State switch
            {
                SlotState.HeldHere => "live here",
                SlotState.Parked => "parked",
                SlotState.InTransit => (slot.Returning ? "in transit from " : "in transit to ") + remoteLabel,
                SlotState.HeldElsewhere => "in use by " + remoteLabel + (remoteOnline ? string.Empty : " (offline)"),
                _ => null,
            };
        }

        string side = Named(slot, holder, fleet);
        return slot?.State switch
        {
            SlotState.HeldHere => "live here",
            SlotState.Parked => "parked",
            SlotState.InTransit => (slot.Returning ? "in transit from " : "in transit to ") + side,
            SlotState.HeldElsewhere => "in use by " + side + (holder is null or { Online: false } ? " (offline)" : string.Empty),
            _ => null,
        };
    }

    private static RemotePeerDashboardView BuildRemotePeerView(
        RemotePeerConfiguration peer,
        PeerTelemetrySnapshot? telemetry)
    {
        bool drift = !string.IsNullOrWhiteSpace(telemetry?.AppVersion)
            && !string.Equals(telemetry.AppVersion, AppComposition.Version, StringComparison.Ordinal);

        List<RemotePeerSideView> sides = telemetry is { Sides.Count: > 0 }
            ? [.. telemetry.Sides.Select(side => new RemotePeerSideView(
                side.Side,
                telemetry.Online && side.Online,
                side.LiveAccount,
                side.Detail,
                side.EffectiveCanRelease))]
            : [.. peer.Policy.Sides.Select(side => new RemotePeerSideView(
                side.Value,
                Online: false,
                LiveAccount: null,
                Detail: telemetry?.LastSyncError ?? "not synced yet",
                CanRelease: PeerSideTelemetry.ResolveCanRelease(side.Value, explicitCanRelease: null)))];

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
        IReadOnlyList<(RemotePeerConfiguration? Config, PeerTelemetrySnapshot? Telemetry, RemotePeerDashboardView View)> PeerEntries);
}
