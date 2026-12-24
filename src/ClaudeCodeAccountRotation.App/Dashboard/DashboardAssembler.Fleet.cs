using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Dashboard;

internal sealed partial class DashboardAssembler
{
    private static List<FleetHolder> CollectActiveFleetHolders(
        IReadOnlyList<AccountCardView> cards,
        FleetDashboardSnapshot fleet)
    {
        List<FleetHolder> holders = [];
        foreach (AccountCardView card in cards)
        {
            if (AccountEmail.Parse(card.Email) is not { IsSuccess: true } parsed)
            {
                continue;
            }

            if (card.Holders is { Count: > 0 } structured)
            {
                foreach (AccountHolderView holder in structured)
                {
                    if (holder.Online)
                    {
                        holders.Add(new FleetHolder(parsed.Value, holder.MachineId, holder.Side, holder.Online, holder.IsLocal));
                    }
                }
            }
            else if (card.IsLive && card.CliLoggedOut is null)
            {
                holders.Add(new FleetHolder(
                    parsed.Value,
                    fleet.LocalMachineId,
                    PeerV2ImportHandler.LocalSideName.Value,
                    Online: true,
                    IsLocal: true));
            }
        }

        return holders;
    }

    private FleetDashboardSnapshot ReadFleetDashboardSnapshot()
    {
        MachineConfiguration? machine = fleetRuntimeConfig?.Machine ?? configuration?.Machine;
        List<(RemotePeerConfiguration? Config, PeerTelemetrySnapshot? Telemetry, RemotePeerDashboardView View)> peerEntries = [];

        if (remotePeerRegistry is null)
        {
            if (peerTelemetryCache is not null)
            {
                foreach (PeerTelemetrySnapshot telemetry in peerTelemetryCache.SnapshotAll())
                {
                    RemotePeerDashboardView view = new(
                        telemetry.MachineId.Value,
                        telemetry.Label,
                        telemetry.Online,
                        Paused: false,
                        telemetry.LastSeenAt,
                        telemetry.LastSyncedAt,
                        telemetry.LastSyncError,
                        telemetry.AppVersion,
                        HasVersionDrift(telemetry.AppVersion),
                        ReportedSides(telemetry));
                    peerEntries.Add((null, telemetry, view));
                }
            }
        }
        else
        {
            foreach (RemotePeerConfiguration peer in remotePeerRegistry.All.OrderBy(static p => p.Machine.Value, StringComparer.Ordinal))
            {
                PeerTelemetrySnapshot? telemetry = peerTelemetryCache?.TryGet(peer.Machine);
                peerEntries.Add((peer, telemetry, BuildRemotePeerView(peer, telemetry)));
            }
        }

        return new FleetDashboardSnapshot(
            (machine ?? MachineConfiguration.Default).Id.Value,
            FleetRuntimeConfig.ResolveDisplayLabel(machine?.Label),
            machine?.SyncPaused ?? false,
            peerEntries);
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

        bool anyLocalSideNeedsFamily = !card.IsLive
            || (slotsEnabled && localSides.Any(side => side.Online && side.LiveAccount != email));
        bool canPullForSwitch = pullAvailableFrom is not null
            && anyLocalSideNeedsFamily
            && LocalCardBlocksRemoteSwitch(card, cliLoggedOut) is null
            && !card.LoginPaused
            && (!card.HasCredentials || card.ParkedSessionCount == 0);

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
                RemoteSwitchTargetView disabled = new(
                    peer.Machine.Value,
                    peer.Label,
                    side.Side,
                    State: "disabled",
                    CanSwitch: false,
                    CanRelease: false);

                if (isActiveOnSide)
                {
                    targets.Add(disabled with
                    {
                        State = "active",
                        CanRelease = sideOnline
                            && !fleet.SyncPaused
                            && !peer.Paused
                            && sideAuthorized
                            && peer.Policy.Scope == PeerScope.FullOperator
                            && side.CanRelease,
                    });
                }
                else if (!peerOnline)
                {
                    targets.Add(disabled with { Reason = peer.Label + " is offline" });
                }
                else if (!sideOnline)
                {
                    targets.Add(disabled with { Reason = side.Side + " on " + peer.Label + " is offline" });
                }
                else if (fleet.SyncPaused || peer.Paused)
                {
                    targets.Add(disabled with { Reason = "Sync is paused" });
                }
                else if (peer.Policy.Scope == PeerScope.ReadOnlyTelemetry)
                {
                    targets.Add(disabled with { Reason = peer.Label + " is read-only" });
                }
                else if (!sideAuthorized)
                {
                    targets.Add(disabled with { Reason = side.Side + " on " + peer.Label + " is not authorized" });
                }
                else if (LocalCardBlocksRemoteSwitch(card, cliLoggedOut) is string blockReason)
                {
                    targets.Add(disabled with { Reason = blockReason });
                }
                else if (parkedOnPeer)
                {
                    targets.Add(disabled with { State = "local", CanSwitch = true, Reason = "Parked on " + peer.Label });
                }
                else if (hasUsableParkedFamily && !card.LoginPaused)
                {
                    targets.Add(disabled with { State = "handoff", CanSwitch = true, Reason = "Hands off a parked token family from this machine" });
                }
                else
                {
                    targets.Add(disabled with { State = "needs-session", Reason = "No free parked token family on " + peer.Label + " or this machine" });
                }
            }
        }

        return targets;
    }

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
        (string side, bool online) = slot?.Record is HolderRecord record && IsRemoteHolder(record, fleet)
            ? ResolveRemoteHolder(record, fleet)
            : (Named(slot, holder, fleet), holder is { Online: true });
        return slot?.State switch
        {
            SlotState.HeldHere => "live here",
            SlotState.Parked => "parked",
            SlotState.InTransit => (slot.Returning ? "in transit from " : "in transit to ") + side,
            SlotState.HeldElsewhere => "in use by " + side + (online ? string.Empty : " (offline)"),
            _ => null,
        };
    }

    private static bool HasVersionDrift(string? appVersion) =>
        !string.IsNullOrWhiteSpace(appVersion)
        && !string.Equals(appVersion, AppComposition.Version, StringComparison.Ordinal);

    private static List<RemotePeerSideView> ReportedSides(PeerTelemetrySnapshot telemetry) =>
        [.. telemetry.Sides.Select(side => new RemotePeerSideView(
            side.Side,
            telemetry.Online && side.Online,
            side.LiveAccount,
            side.Detail,
            side.EffectiveCanRelease))];

    private static RemotePeerDashboardView BuildRemotePeerView(
        RemotePeerConfiguration peer,
        PeerTelemetrySnapshot? telemetry)
    {
        List<RemotePeerSideView> sides = telemetry is { Sides.Count: > 0 }
            ? ReportedSides(telemetry)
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
            HasVersionDrift(telemetry?.AppVersion),
            sides,
            CanRemoteSwitch: peer.Policy.Scope == PeerScope.FullOperator);
    }

    private sealed record FleetDashboardSnapshot(
        string LocalMachineId,
        string LocalMachineLabel,
        bool SyncPaused,
        IReadOnlyList<(RemotePeerConfiguration? Config, PeerTelemetrySnapshot? Telemetry, RemotePeerDashboardView View)> PeerEntries)
    {
        public IReadOnlyList<RemotePeerDashboardView> RemotePeers { get; } = [.. PeerEntries.Select(static entry => entry.View)];
    }
}
