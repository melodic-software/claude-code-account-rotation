using System.Text.Json.Serialization;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using Microsoft.AspNetCore.Http;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static partial class SwitchEndpoints
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record SmartSwitchBody(string? Machine, string? Side, string? TargetAccount, bool DryRun = false);

    internal sealed record SmartSwitchServices(
        LocalAutoRotator Rotator,
        FleetRuntimeConfig Runtime,
        PeerTelemetryCache Telemetry,
        DiagnosticsRingBuffer Diagnostics);

    private static async Task<IResult> HandleSmartSwitchAsync(
        HttpRequest request,
        SmartSwitchBody body,
        [AsParameters] SmartSwitchServices services,
        CancellationToken cancellationToken)
    {
        (LocalAutoRotator rotator, FleetRuntimeConfig runtime, PeerTelemetryCache telemetry, DiagnosticsRingBuffer diagnostics) = services;
        bool isMcp = AppHeaders.IsMcp(request);
        if (isMcp && !body.DryRun && !runtime.LocalAutomation.AllowMcpLocalSwitch)
        {
            return Forbidden("MCP switching is disabled. Use dryRun or enable localAutomation.allowMcpLocalSwitch.");
        }

        MachineId local = runtime.Machine.Id;
        Result<MachineId, string> machine = MachineId.Parse(body.Machine ?? local.Value);
        if (machine.IsFailure || (body.Side is not null && !SideName.IsValidSegment(body.Side)))
        {
            return Results.BadRequest(new { error = "Invalid machine id or side name." });
        }

        AccountEmail? requested = null;
        if (body.TargetAccount is not null)
        {
            Result<AccountEmail, string> email = AccountEmail.Parse(body.TargetAccount);
            if (email.IsFailure)
            {
                return Results.BadRequest(new { error = email.Error });
            }

            requested = email.Value;
        }

        MachineId id = machine.Value == MachineId.Local ? local : machine.Value;
        SideName side = ResolveSide(id, local, body.Side, telemetry);
        Result<SideSwitchPlan, SideSwitchFailure> result = await rotator.SmartSwitchAsync(
            new TargetId(id, side), requested, body.DryRun, isMcp, cancellationToken);
        return result.Match(
            plan => Results.Ok(new
            {
                body.DryRun,
                machine = plan.Target.Machine.Value,
                side = plan.Target.Side.Value,
                previousAccount = plan.PreviousAccount?.Value,
                targetAccount = plan.Account.Value,
            }),
            error => error.Refusal == LocalAutoRotator.McpDisabled
                ? Forbidden(error.Message)
                : EndpointRefusals.Refused(error.Refusal, error.Message));

        IResult Forbidden(string message)
        {
            diagnostics.RecordRefusal(nameof(SwitchEndpoints), LocalAutoRotator.McpDisabled, message, StatusCodes.Status403Forbidden);
            return Results.Json(new SwitchRefusalView(LocalAutoRotator.McpDisabled, message), statusCode: StatusCodes.Status403Forbidden);
        }
    }

    private static SideName ResolveSide(MachineId id, MachineId local, string? side, PeerTelemetryCache telemetry)
    {
        if (id == local)
        {
            return PeerV2ImportHandler.ResolveTargetSide(side);
        }

        if (side is null or "local")
        {
            side = telemetry.TryGet(id)?.Sides.FirstOrDefault(static s => PeerSideTelemetry.IsNativeSideName(s.Side))?.Side;
        }

        return new SideName(side ?? "local");
    }
}

internal sealed class SmartSideSwitch(
    SwitchEndpoints.LocalSwitchServices local,
    SideEndpoints.SideSwitchServices wsl,
    SideEndpoints.RemoteSideServices remote,
    FleetRuntimeConfig runtime) : ISideSwitch
{
    public Task<PeerTelemetrySnapshot> ReadLocalAsync(CancellationToken cancellationToken) =>
        remote.Sync.BuildLocalTelemetryAsync(cancellationToken);

    public async Task<SideSwitchFailure?> ApplyAsync(SideSwitchPlan plan, CancellationToken cancellationToken)
    {
        IResult outcome = await ExecuteAsync(plan, cancellationToken);
        if (outcome is IStatusCodeHttpResult { StatusCode: >= 200 and < 300 })
        {
            return null;
        }

        return outcome is IValueHttpResult { Value: SwitchRefusalView refusal }
            ? new SideSwitchFailure(refusal.Refusal, refusal.Message)
            : new SideSwitchFailure("SwitchFailed", "The side refused the switch.");
    }

    private Task<IResult> ExecuteAsync(SideSwitchPlan plan, CancellationToken cancellationToken)
    {
        if (plan.Target.Machine != runtime.Machine.Id)
        {
            return SideEndpoints.ExecuteRemoteAsync(plan.Target, plan.Account, remote, plan, cancellationToken);
        }

        return plan.Target.Side == PeerV2ImportHandler.LocalSideName
            ? SwitchEndpoints.ExecuteLocalAsync(plan.Account, local, plan, cancellationToken)
            : SideEndpoints.ExecuteSideAsync(
                new SideEndpoints.SideSwitchRequest(plan.Target.Side, plan.Account, QuarantineForeignFamily: false, plan), wsl, cancellationToken);
    }
}
