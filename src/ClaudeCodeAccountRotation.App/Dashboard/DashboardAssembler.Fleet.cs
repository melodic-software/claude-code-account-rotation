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
        MachineConfiguration? machine = _fleetRuntimeConfig?.Machine ?? _configuration?.Machine;
        List<(RemotePeerConfiguration? Config, PeerTelemetrySnapshot? Telemetry, RemotePeerDashboardView View)> peerEntries = [];

        if (_remotePeerRegistry is null)
        {
            if (_peerTelemetryCache is not null)
            {
                foreach (PeerTelemetrySnapshot telemetry in _peerTelemetryCache.SnapshotAll())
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
            foreach (RemotePeerConfiguration peer in _remotePeerRegistry.All.OrderBy(static p => p.Machine.Value, StringComparer.Ordinal))
            {
                PeerTelemetrySnapshot? telemetry = _peerTelemetryCache?.TryGet(peer.Machine);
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
        PeerPresence presence = ReadPeerPresence(email, fleet);
        IReadOnlyList<AccountHolderView> holders = [.. LocalHolders(card, email, localSides, fleet), .. presence.Holders];
        IReadOnlyList<string> activeHolders = card.ActiveHolders ?? [];
        activeHolders =
        [
            .. activeHolders,
            .. presence.Holders
                .Where(static holder => holder.Online)
                .Select(static holder => FormatRemoteHolderDisplayLabel(holder.MachineLabel, new SideName(holder.Side)))
                .Except(activeHolders, StringComparer.OrdinalIgnoreCase),
        ];

        bool anyLocalSideNeedsFamily = !card.IsLive
            || (slotsEnabled && localSides.Any(side => side.Online && side.LiveAccount != email));
        bool canPullForSwitch = presence.PullAvailableFrom is not null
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

        List<RemoteSwitchTargetView> remoteTargets = BuildRemoteSwitchTargets(
            new RemoteSwitchSource(card, email, cliLoggedOut, hasUsableParkedFamily), fleet);

        return card with
        {
            CanSwitchHere = canSwitchHere,
            OfferedTo = offeredTo,
            ActiveHolders = activeHolders,
            IsMultiActive = holders.Count(static h => h.Online) >= 2 || activeHolders.Count >= 2,
            Holders = holders,
            PeerLoggedInMachines = presence.LoggedIn,
            PeerStoredSecrets = presence.StoredSecrets,
            PeerPullAvailableFrom = canPullForSwitch ? presence.PullAvailableFrom : null,
            RemoteTargets = remoteTargets,
        };
    }

    private static List<AccountHolderView> LocalHolders(
        AccountCardView card,
        AccountEmail email,
        IReadOnlyList<WslSideState> localSides,
        FleetDashboardSnapshot fleet)
    {
        List<AccountHolderView> holders = [];
        if (card.IsLive)
        {
            holders.Add(new AccountHolderView(
                fleet.LocalMachineId,
                fleet.LocalMachineLabel,
                PeerV2ImportHandler.LocalSideName.Value,
                IsLocal: true,
                Online: true));
        }

        holders.AddRange(localSides
            .Where(side => side.LiveAccount == email)
            .Select(side => new AccountHolderView(
                fleet.LocalMachineId,
                fleet.LocalMachineLabel,
                side.Side.Value,
                IsLocal: true,
                Online: side.Online)));
        return holders;
    }

    private static PeerPresence ReadPeerPresence(AccountEmail email, FleetDashboardSnapshot fleet)
    {
        List<AccountHolderView> holders = [];
        List<string> loggedIn = [];
        List<string> storedSecrets = [];
        string? pullAvailableFrom = null;
        foreach ((RemotePeerConfiguration? peer, PeerTelemetrySnapshot? telemetry, _) in fleet.PeerEntries)
        {
            if (telemetry is null)
            {
                continue;
            }

            string peerLabel = peer?.Label ?? telemetry.Label;
            holders.AddRange(PeerHolders(email, peer, telemetry));
            if (telemetry.LoggedInAccounts.Any(account => Names(account, email)))
            {
                loggedIn.Add(peerLabel);
            }

            if (telemetry.StoredSecretAccounts.Any(secret =>
                Names(secret.Email, email) && (secret.HasConsoleApiKey || secret.HasAdminKey || secret.HasCiToken)))
            {
                storedSecrets.Add(peerLabel);
            }

            if (pullAvailableFrom is null && !fleet.SyncPaused && OffersParkedFamily(email, peer, telemetry))
            {
                pullAvailableFrom = peerLabel;
            }
        }

        return new PeerPresence(holders, loggedIn, storedSecrets, pullAvailableFrom);
    }

    private static bool Names(string? account, AccountEmail email) =>
        string.Equals(account, email.Value, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<AccountHolderView> PeerHolders(
        AccountEmail email,
        RemotePeerConfiguration? peer,
        PeerTelemetrySnapshot telemetry) =>
        telemetry.Sides
            .Where(side => Names(side.LiveAccount, email))
            .Select(side => new AccountHolderView(
                (peer?.Machine ?? telemetry.MachineId).Value,
                peer?.Label ?? telemetry.Label,
                side.Side,
                IsLocal: false,
                Online: telemetry.Online && side.Online && peer?.Paused != true));

    private static bool OffersParkedFamily(AccountEmail email, RemotePeerConfiguration? peer, PeerTelemetrySnapshot telemetry) =>
        peer is { Paused: false }
        && telemetry.Online
        && PeerScopePolicy.CanPullParkedFamily(peer.Policy.Scope)
        && telemetry.ParkedPullableAccounts?.Any(account => Names(account, email)) == true;

    private static List<RemoteSwitchTargetView> BuildRemoteSwitchTargets(RemoteSwitchSource source, FleetDashboardSnapshot fleet)
    {
        List<RemoteSwitchTargetView> targets = [];
        foreach ((RemotePeerConfiguration? peer, PeerTelemetrySnapshot? telemetry, RemotePeerDashboardView peerView) in fleet.PeerEntries)
        {
            if (peer is not null)
            {
                bool syncPaused = fleet.SyncPaused || peer.Paused;
                targets.AddRange(peerView.Sides.Select(side => RemoteSwitchTarget(source, peer, telemetry, side, syncPaused)));
            }
        }

        return targets;
    }

    private static RemoteSwitchTargetView RemoteSwitchTarget(
        RemoteSwitchSource source,
        RemotePeerConfiguration peer,
        PeerTelemetrySnapshot? telemetry,
        RemotePeerSideView side,
        bool syncPaused)
    {
        RemoteSwitchTargetView disabled = new(
            peer.Machine.Value,
            peer.Label,
            side.Side,
            State: "disabled",
            CanSwitch: false,
            CanRelease: false);
        string? unreachable = UnreachableReason(peer, telemetry, side, syncPaused);
        if (Names(side.LiveAccount, source.Email))
        {
            return disabled with
            {
                State = "active",
                CanRelease = unreachable is null && peer.Policy.Scope == PeerScope.FullOperator && side.CanRelease,
            };
        }

        if ((unreachable ?? LocalCardBlocksRemoteSwitch(source.Card, source.CliLoggedOut)) is string blockReason)
        {
            return disabled with { Reason = blockReason };
        }

        if (peer.Policy.Scope == PeerScope.FullOperator
            && telemetry?.ParkedPullableAccounts?.Any(account => Names(account, source.Email)) == true)
        {
            return disabled with { State = "local", CanSwitch = true, Reason = "Parked on " + peer.Label };
        }

        return source.HasUsableParkedFamily && !source.Card.LoginPaused
            ? disabled with { State = "handoff", CanSwitch = true, Reason = "Hands off a parked token family from this machine" }
            : disabled with { State = "needs-session", Reason = "No free parked token family on " + peer.Label + " or this machine" };
    }

    private static string? UnreachableReason(
        RemotePeerConfiguration peer,
        PeerTelemetrySnapshot? telemetry,
        RemotePeerSideView side,
        bool syncPaused)
    {
        if (telemetry?.Online != true)
        {
            return peer.Label + " is offline";
        }

        if (!side.Online)
        {
            return side.Side + " on " + peer.Label + " is offline";
        }

        if (syncPaused)
        {
            return "Sync is paused";
        }

        if (peer.Policy.Scope == PeerScope.ReadOnlyTelemetry)
        {
            return peer.Label + " is read-only";
        }

        return peer.Policy.IsOutboundSideAuthorized(new SideName(side.Side), telemetry.Sides.Select(static reported => reported.Side))
            ? null
            : side.Side + " on " + peer.Label + " is not authorized";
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

    private static string Named(SlotSnapshot? slot, WslSideState? holder, FleetDashboardSnapshot fleet)
    {
        if (slot?.Record is HolderRecord record && IsRemoteHolder(record, fleet))
        {
            return ResolveRemoteHolder(record, fleet).Label;
        }

        return slot?.Record?.Side.Value ?? holder?.Side.Value ?? PeerV2ImportHandler.LocalSideName.Value;
    }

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

    private sealed record PeerPresence(
        IReadOnlyList<AccountHolderView> Holders,
        IReadOnlyList<string> LoggedIn,
        IReadOnlyList<string> StoredSecrets,
        string? PullAvailableFrom);

    private sealed record RemoteSwitchSource(
        AccountCardView Card,
        AccountEmail Email,
        bool CliLoggedOut,
        bool HasUsableParkedFamily);

    private sealed record FleetDashboardSnapshot(
        string LocalMachineId,
        string LocalMachineLabel,
        bool SyncPaused,
        IReadOnlyList<(RemotePeerConfiguration? Config, PeerTelemetrySnapshot? Telemetry, RemotePeerDashboardView View)> PeerEntries)
    {
        public IReadOnlyList<RemotePeerDashboardView> RemotePeers { get; } = [.. PeerEntries.Select(static entry => entry.View)];
    }
}
