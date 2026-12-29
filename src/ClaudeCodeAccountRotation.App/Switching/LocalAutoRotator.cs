using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Routing;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed record SideSwitchPlan(TargetId Target, AccountEmail Account, AccountEmail? PreviousAccount, string Trigger)
{
    public bool Automatic => Trigger == LocalAutoRotator.AutoTrigger;
}

internal sealed record SideSwitchFailure(string Refusal, string Message);

internal interface ISideSwitch
{
    Task<PeerTelemetrySnapshot> ReadLocalAsync(CancellationToken cancellationToken);

    Task<SideSwitchFailure?> ApplyAsync(SideSwitchPlan plan, CancellationToken cancellationToken);
}

internal sealed record RotationFleet(
    FleetHolderReader Holders,
    RosterFile Roster,
    RemotePeerRegistry Peers,
    PeerTelemetryCache Telemetry,
    FleetRuntimeConfig Runtime);

internal sealed class LocalAutoRotator(
    RotationFleet fleet,
    QuotaState quota,
    ISideSwitch switches,
    AppEventBus events,
    TimeProvider clock) : IDisposable
{
    internal const string McpDisabled = "McpLocalSwitchDisabled";
    private const string McpTrigger = "mcp_switch";
    internal const string AutoTrigger = "auto_local";
    private const string Exhausted = "NoEligibleLocalAccount";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<TargetId, DateTimeOffset> _cooldowns = [];

    public async Task HandleAsync(AppEvent evt, CancellationToken cancellationToken)
    {
        LocalAutomationOptions policy = fleet.Runtime.LocalAutomation;
        if (!policy.Enabled || evt.Type is not (AppEventTypes.QuotaUpdated or AppEventTypes.QuotaMerged or AppEventTypes.PeerSynced))
        {
            return;
        }

        if (evt.Type == AppEventTypes.PeerSynced)
        {
            if (policy.IncludeRemotePeers && !fleet.Runtime.SyncPaused)
            {
                await EvaluateHoldersAsync(null, evt.Payload["machineId"]?.GetValue<string>(), cancellationToken);
            }

            return;
        }

        if (AccountEmail.Parse(evt.Payload["account"]?.GetValue<string>() ?? string.Empty) is { IsSuccess: true } parsed
            && Breach(parsed.Value, policy) is not null)
        {
            await EvaluateHoldersAsync(parsed.Value, null, cancellationToken);
        }
    }

    private ThresholdBreach? Breach(AccountEmail account, LocalAutomationOptions policy) =>
        ProactiveRotationPolicy.EvaluateThreshold(
            quota.MergedLimitsFor(account), clock.GetUtcNow(), policy.FiveHourThresholdPercent, policy.SevenDayThresholdPercent);

    private async Task EvaluateHoldersAsync(AccountEmail? account, string? machine, CancellationToken cancellationToken)
    {
        await quota.CurrentRun.WaitAsync(cancellationToken);
        IReadOnlyList<FleetHolder> holders = await fleet.Holders.ReadActiveHoldersAsync(cancellationToken);
        foreach (FleetHolder holder in holders)
        {
            if (!holder.Online || (account.HasValue && holder.Account != account)
                || (machine is not null && holder.MachineId != machine))
            {
                continue;
            }

            TargetId target = new(new MachineId(holder.MachineId), new SideName(holder.Side));
            try
            {
                await RotateAsync(target, holder, cancellationToken);
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                PublishFailure(target, holder.Account, exception.GetType().Name);
            }
        }
    }

    private async Task RotateAsync(TargetId target, FleetHolder holder, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            LocalAutomationOptions policy = fleet.Runtime.LocalAutomation;
            if (!policy.Enabled || (!holder.IsLocal && (!policy.IncludeRemotePeers || RemoteSide(target) is null))
                || _cooldowns.GetValueOrDefault(target) > clock.GetUtcNow()
                || Breach(holder.Account, policy) is not ThresholdBreach breach)
            {
                return;
            }

            _cooldowns[target] = clock.GetUtcNow().AddMinutes(policy.CooldownMinutes);
            _ = events.Publish(AppEventTypes.LocalThresholdHit, new JsonObject
            {
                ["machine"] = target.Machine.Value,
                ["side"] = target.Side.Value,
                ["account"] = holder.Account.Value,
                ["window"] = breach.WindowLabel,
                ["percent"] = breach.Percent,
                ["threshold"] = breach.ThresholdPercent,
                ["resetsAt"] = breach.ResetsAt,
            });
            Result<SideSwitchPlan, SideSwitchFailure> planned = await PlanAsync(
                target, null, holder.Account, AutoTrigger, cancellationToken);
            SideSwitchFailure? failure = planned.IsFailure
                ? planned.Error
                : await ApplyPlanAsync(planned.Value, holder.Account, cancellationToken);
            if (failure is not null)
            {
                PublishFailure(target, holder.Account, failure.Refusal);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void PublishFailure(TargetId target, AccountEmail account, string refusal) =>
        events.Publish(refusal == Exhausted ? AppEventTypes.FleetExhausted : AppEventTypes.LocalRotationFailed, new JsonObject
        {
            ["trigger"] = AutoTrigger,
            ["machine"] = target.Machine.Value,
            ["side"] = target.Side.Value,
            ["account"] = account.Value,
            ["refusal"] = refusal,
        });

    public async Task<Result<SideSwitchPlan, SideSwitchFailure>> SmartSwitchAsync(
        TargetId target,
        AccountEmail? requested,
        bool dryRun,
        bool isMcp,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            Result<SideSwitchPlan, SideSwitchFailure> planned = await PlanAsync(
                target, requested, null, isMcp ? McpTrigger : "smart_switch", cancellationToken);
            if (dryRun || planned.IsFailure)
            {
                return planned;
            }

            return await ApplyPlanAsync(planned.Value, expected: null, cancellationToken) is SideSwitchFailure failure
                ? Result<SideSwitchPlan, SideSwitchFailure>.Failure(failure)
                : planned;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Result<SideSwitchPlan, SideSwitchFailure>> PlanAsync(
        TargetId target,
        AccountEmail? requested,
        AccountEmail? expected,
        string trigger,
        CancellationToken cancellationToken)
    {
        PeerTelemetrySnapshot local = await switches.ReadLocalAsync(cancellationToken);
        bool here = target.Machine == local.MachineId;
        PeerSideTelemetry? side = here
            ? local.Sides.FirstOrDefault(s => s.Side == target.Side.Value && s.Online)
            : RemoteSide(target);
        if (side is null)
        {
            return Refuse("SideOffline", "The side must be online and authorized for switching.");
        }

        AccountEmail? previous = AccountEmail.Parse(side.LiveAccount ?? string.Empty) is { IsSuccess: true } parsed ? parsed.Value : null;
        if (expected is not null && previous != expected)
        {
            return Refuse("LiveNameStale", "The live account changed before rotation.");
        }

        IReadOnlyList<FleetHolder> holders = await fleet.Holders.ReadActiveHoldersAsync(cancellationToken);
        Roster roster = await fleet.Roster.ReadAsync(cancellationToken);
        LocalAutomationOptions policy = fleet.Runtime.LocalAutomation;
        ProactiveSelectionResult selection = SelectTarget(
            roster, holders, AvailableAccounts(local, target, here), requested, policy);
        if (selection.TargetAccount is not AccountEmail account)
        {
            return Refuse(Exhausted, selection.Reason);
        }

        return Result<SideSwitchPlan, SideSwitchFailure>.Success(new SideSwitchPlan(target, account, previous, trigger));
    }

    private Task<SideSwitchFailure?> ApplyPlanAsync(SideSwitchPlan plan, AccountEmail? expected, CancellationToken cancellationToken)
    {
        LocalAutomationOptions policy = fleet.Runtime.LocalAutomation;
        if (plan.Trigger == McpTrigger && !policy.AllowMcpLocalSwitch)
        {
            return Task.FromResult<SideSwitchFailure?>(new(McpDisabled, "MCP switching was disabled before the switch could run."));
        }

        bool remote = plan.Target.Machine != fleet.Runtime.Machine.Id;
        if (remote && RemoteSide(plan.Target) is null)
        {
            return Task.FromResult<SideSwitchFailure?>(new("SideOffline", "The side is no longer online or authorized for switching."));
        }

        if (expected is not null && (!policy.Enabled || (remote && !policy.IncludeRemotePeers) || Breach(expected.Value, policy) is null))
        {
            return Task.FromResult<SideSwitchFailure?>(new("RotationCancelled", "The account no longer needs automatic rotation."));
        }

        return switches.ApplyAsync(plan, cancellationToken);
    }

    private ProactiveSelectionResult SelectTarget(
        Roster roster,
        IReadOnlyList<FleetHolder> holders,
        HashSet<string> available,
        AccountEmail? requested,
        LocalAutomationOptions policy)
    {
        DateTimeOffset now = clock.GetUtcNow();
        List<BurnCandidate> candidates = [];
        foreach (RosterEntry entry in roster.Entries)
        {
            if ((!requested.HasValue || entry.Email == requested) && !entry.BacksCiRole && available.Contains(entry.Email.Value))
            {
                candidates.Add(BurnCandidate.From(entry, quota.MergedLimitsFor(entry.Email), now, candidates.Count));
            }
        }

        return ProactiveRotationPolicy.SelectLocalTarget(new LocalSelectionRequest(
            candidates, holders, now, policy.FiveHourThresholdPercent, policy.SevenDayThresholdPercent,
            BurnPolicy: new BurnPolicy(BurnNowWindowHours: fleet.Runtime.CiAutomation.BurnNowWindowHours)));
    }

    private HashSet<string> AvailableAccounts(PeerTelemetrySnapshot local, TargetId target, bool here)
    {
        HashSet<string> accounts = new(local.ParkedPullableAccounts ?? [], StringComparer.OrdinalIgnoreCase);
        if (!here && fleet.Telemetry.TryGet(target.Machine)?.ParkedPullableAccounts is { } remote)
        {
            accounts.UnionWith(remote);
        }

        return accounts;
    }

    private PeerSideTelemetry? RemoteSide(TargetId target)
    {
        if (fleet.Runtime.SyncPaused
            || fleet.Peers.ForMachine(target.Machine) is not { Paused: false, Policy.Scope: PeerScope.FullOperator } peer
            || fleet.Telemetry.TryGet(target.Machine) is not { Online: true } snapshot
            || !peer.Policy.IsOutboundSideAuthorized(target.Side, snapshot.Sides.Select(static side => side.Side)))
        {
            return null;
        }

        return snapshot.Sides.FirstOrDefault(side => side.Online && side.Side == target.Side.Value);
    }

    private static Result<SideSwitchPlan, SideSwitchFailure> Refuse(string reason, string message) =>
        Result<SideSwitchPlan, SideSwitchFailure>.Failure(new SideSwitchFailure(reason, message));

    public void Dispose() => _gate.Dispose();
}
