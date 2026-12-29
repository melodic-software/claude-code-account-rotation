using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using static ClaudeCodeAccountRotation.App.Endpoints.EndpointRefusals;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static class SideEndpoints
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder mutations = routes.MapGroup("/api").AddEndpointFilter<SameOriginMutationFilter>();

        mutations.MapPost("/sides/{side}/accounts/{email}/switch", HandleSideSwitchAsync);
        mutations.MapPost("/sides/{side}/usage-observation", HandleSideUsageObservation);

        mutations.MapPost("/sides/{side}/release", static async (
            string side,
            bool? quarantineForeignFamily,
            [AsParameters] SideReleaseServices services,
            CancellationToken cancellationToken) =>
        {
            (WslSwitch coordinator, DashboardState state, PeerSyncTrigger syncTrigger, AppEventBus eventBus) = services;
            SideName named = new(side);
            Result<WslSwitchOutcome, SwitchRefusal> outcome =
                await coordinator.ReleaseAsync(named, quarantineForeignFamily == true, cancellationToken);
            if (outcome.IsSuccess)
            {
                state.Publish(current => current with { HandOffBanner = null });
                syncTrigger.NotifyLocalMutation();
                PublishSideRelease(eventBus, named, outcome.Value.ParkedAs?.Value);
            }
            else if (await coordinator.HandOffInFlightAsync(cancellationToken))
            {
                string inTransitBanner = "A release from " + named.Value + " is in transit; waiting for " + named.Value + " to reconcile";
                state.Publish(current => current with { HandOffBanner = current.HandOffBanner ?? inTransitBanner });
            }

            return View(outcome);
        });

        mutations.MapPost("/sides/transit/cancel", static async (WslSwitch coordinator, CancellationToken cancellationToken) =>
        {
            Result<string, string> cancelled = await coordinator.CancelAsync(cancellationToken);
            return cancelled.Match(
                static said => Results.Ok(new { cancelled = true, detail = said }),
                static reason => Refused("CancelUnavailable", reason));
        });

        mutations.MapPost("/sides/{side}/start", static async (
            string side,
            SideSupervisor supervisor,
            AppEventBus eventBus,
            CancellationToken cancellationToken) =>
        {
            SideName named = new(side);
            Result<string, string> started = await supervisor.BringUpAsync(named, cancellationToken);
            if (started.IsSuccess)
            {
                _ = eventBus.Publish(AppEventTypes.SideChanged, new JsonObject
                {
                    ["side"] = named.Value,
                    ["action"] = "start",
                });
            }

            return started.Match(
                static detail => Results.Ok(new { started = true, detail }),
                ErrorConflict);
        });

        mutations.MapPost("/machines/{machine}/sides/{side}/switch", HandleRemoteMachineSwitchAsync);
        mutations.MapPost("/machines/{machine}/sides/{side}/release", HandleRemoteMachineReleaseAsync);

        routes.MapGet("/api/sides", static async (
            WslSwitch coordinator,
            WslReconciliationScheduler reconciler,
            FleetRuntimeConfig runtimeConfig,
            CancellationToken cancellationToken) =>
        {
            reconciler.Trigger();
            string machineLabel = runtimeConfig.DashboardMachineLabel;
            return Results.Ok((await coordinator.ReadSidesAsync(cancellationToken))
                .Select(state => new SideLineView(
                    state.Side.Value,
                    state.Online,
                    state.LiveAccount?.Value,
                    state.Detail,
                    state.CanStart,
                    state.VersionDrift,
                    machineLabel,
                    state.Version))
                .ToList());
        });

        routes.MapGet("/api/sides/{side}", static async (
            string side,
            WslSwitch coordinator,
            WslReconciliationScheduler reconciler,
            CancellationToken cancellationToken) =>
        {
            reconciler.Trigger();
            WslSideState state = await coordinator.ReadSideAsync(new SideName(side), cancellationToken);
            return Results.Ok(new SideStateView(state.Side.Value, state.Online, state.LiveAccount?.Value, state.Detail, state.VersionDrift));
        });
    }

    internal sealed record SideReleaseServices(
        WslSwitch Coordinator,
        DashboardState State,
        PeerSyncTrigger SyncTrigger,
        AppEventBus EventBus);

    internal sealed record SideSwitchRequest(SideName Side, AccountEmail Account, bool QuarantineForeignFamily, SideSwitchPlan? Plan = null);

    internal sealed record SideSwitchServices(
        WslSwitch Coordinator,
        QuotaRefreshWorker Worker,
        QuotaRefresh Refresh,
        DashboardState State,
        ProfileFolderStore Profiles,
        ClaudeStateFile StateFile,
        ICredentialPairStore Pairs,
        SharedStoreSlots Slots,
        LiveOwnerRecord LiveOwner,
        RosterFile RosterFile,
        ParkedFamilyHandover HandoffService,
        PeerSyncTrigger SyncTrigger,
        AppEventBus EventBus);

    private static IResult HandleSideUsageObservation(
        string side,
        JsonElement body,
        DashboardState state,
        QuotaState quota)
    {
        if (!SideName.IsValidSegment(side))
        {
            return Results.BadRequest(new { error = "invalid side name" });
        }

        if (body.ValueKind != JsonValueKind.Object)
        {
            return Results.BadRequest(new { error = "observation body must be a JSON object" });
        }

        if (JsonInstant.Read(body, "capturedAt") is not DateTimeOffset capturedAt)
        {
            return Results.BadRequest(new { error = "capturedAt is required" });
        }

        string? emailText = ReadText(body, "account");
        Result<AccountEmail, string> parsedEmail = AccountEmail.Parse(emailText ?? string.Empty);
        if (parsedEmail.IsFailure)
        {
            return Results.BadRequest(new { error = parsedEmail.Error });
        }

        double? fiveHourPercent = ReadPercent(body, "fiveHourPercent");
        double? sevenDayPercent = ReadPercent(body, "sevenDayPercent");
        if (fiveHourPercent is null && sevenDayPercent is null)
        {
            return Results.BadRequest(new { error = "at least one usage window percentage is required" });
        }

        StatuslineSnapshot snapshot = new(
            capturedAt,
            ReadText(body, "sessionId"),
            parsedEmail.Value,
            fiveHourPercent,
            JsonInstant.Read(body, "fiveHourResetsAt"),
            sevenDayPercent,
            JsonInstant.Read(body, "sevenDayResetsAt"));

        SideName named = new(side);
        if (state.Read().SidePreSwitchWindows?.GetValueOrDefault(named) is PreSwitchWindows before)
        {
            if (before.StillCarriedBy(snapshot))
            {
                return Results.Ok(new { accepted = false, reason = "pre_switch_carryover" });
            }

            state.Publish(current => current.WithoutObservedSidePreSwitchWindows(named, before));
        }

        quota.RecordObservation(UsageSnapshot.FromStatusline(snapshot, parsedEmail.Value));
        return Results.Ok(new { accepted = true });
    }

    private static string? ReadText(JsonElement body, string key) =>
        body.TryGetProperty(key, out JsonElement element) && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;

    private static double? ReadPercent(JsonElement body, string key) =>
        body.TryGetProperty(key, out JsonElement value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetDouble(out double parsed)
        && double.IsFinite(parsed)
        && parsed is >= 0 and <= 100
            ? parsed
            : null;

    private static async Task<IResult> HandleSideSwitchAsync(
        string side,
        string email,
        // Nullable: a minimal-API `bool` is required, and the ordinary switch sends no query.
        // https://learn.microsoft.com/en-us/aspnet/core/fundamentals/minimal-apis/parameter-binding#optional-parameters
        bool? quarantineForeignFamily,
        [AsParameters] SideSwitchServices services,
        CancellationToken cancellationToken)
    {
        Result<AccountEmail, string> target = AccountEmail.Parse(email);
        if (target.IsFailure)
        {
            return Results.BadRequest(new { error = target.Error });
        }

        return await ExecuteSideAsync(
            new SideSwitchRequest(new SideName(side), target.Value, quarantineForeignFamily == true), services, cancellationToken);
    }

    internal static async Task<IResult> ExecuteSideAsync(
        SideSwitchRequest request, SideSwitchServices services, CancellationToken cancellationToken)
    {
        (SideName named, AccountEmail email, _, SideSwitchPlan? plan) = request;
        await services.Worker.PrepareForSwitchAsync(plan?.Automatic == true, cancellationToken);

        Result<Unit, SwitchRefusal> retried = await services.Refresh.RetryPausedLoginAsync(email, cancellationToken);
        if (retried.IsFailure)
        {
            return View(Result<WslSwitchOutcome, SwitchRefusal>.Failure(retried.Error));
        }

        StatuslineSnapshot? before = (await services.Coordinator.ReadSideAsync(named, cancellationToken)).Usage;
        Result<WslSwitchOutcome, SwitchRefusal> outcome = await SwitchWithFleetPullAsync(services, request, cancellationToken);

        if (outcome.IsSuccess)
        {
            PublishSideWindows(services.State, named, before, inTransitBanner: null);
            services.SyncTrigger.NotifyLocalMutation();
            PublishSideSwitch(services.EventBus, named, outcome.Value.Now?.Value ?? email.Value, outcome.Value.ParkedAs?.Value, plan?.Trigger);
            return View(outcome);
        }

        if (await services.Coordinator.HandOffInFlightAsync(cancellationToken))
        {
            PublishSideWindows(
                services.State,
                named,
                before,
                email.Value + " is in transit to " + named.Value + "; waiting for " + named.Value + " to reconcile");
        }

        if (outcome.Error == SwitchRefusal.NoFreeSessionFamily)
        {
            WindowsHold hold = await new WindowsHoldResolver(services.Profiles, services.LiveOwner, services.Slots.LocalMachine)
                .ReadAsync(services.StateFile, services.Pairs, cancellationToken);
            IReadOnlyList<string> holders = await SessionFamilyEndpoints.ReadActiveHolderLabelsAsync(
                email, hold, services.Profiles.FolderPathFor(email), services.Slots, cancellationToken);
            return Refused(outcome.Error, holders);
        }

        return View(outcome);
    }

    internal static void PublishSideSwitch(AppEventBus eventBus, SideName side, string account, string? previousAccount, string? trigger = null)
    {
        eventBus.PublishSwitch(trigger, new JsonObject
        {
            ["scope"] = "side",
            ["side"] = side.Value,
            ["account"] = account,
            ["previousAccount"] = previousAccount,
        });
        _ = eventBus.Publish(AppEventTypes.SideChanged, new JsonObject
        {
            ["side"] = side.Value,
            ["action"] = "switch",
            ["account"] = account,
            ["previousAccount"] = previousAccount,
        });
    }

    internal static void PublishSideRelease(AppEventBus eventBus, SideName side, string? previousAccount) =>
        eventBus.Publish(AppEventTypes.SideChanged, new JsonObject
        {
            ["side"] = side.Value,
            ["action"] = "release",
            ["previousAccount"] = previousAccount,
        });

    private static async Task<Result<WslSwitchOutcome, SwitchRefusal>> SwitchWithFleetPullAsync(
        SideSwitchServices services,
        SideSwitchRequest request,
        CancellationToken cancellationToken)
    {
        (SideName side, AccountEmail target, bool quarantineForeignFamily, SideSwitchPlan? plan) = request;
        AccountEmail? expected = plan?.PreviousAccount;
        Result<WslSwitchOutcome, SwitchRefusal> outcome =
            await services.Coordinator.SwitchToAsync(side, target, quarantineForeignFamily, expected, cancellationToken);
        if (outcome.IsSuccess
            || !NeedsCredentials(outcome.Error)
            || (await services.RosterFile.ReadAsync(cancellationToken)).Find(target) is null)
        {
            return outcome;
        }

        Result<ParkedFamilyPullResult, string> pulled = await services.HandoffService.TryPullFromFleetAsync(target, cancellationToken);
        return pulled.IsSuccess
            ? await services.Coordinator.SwitchToAsync(side, target, quarantineForeignFamily, expected, cancellationToken)
            : outcome;
    }

    private static void PublishSideWindows(DashboardState state, SideName side, StatuslineSnapshot? before, string? inTransitBanner)
    {
        var windows = PreSwitchWindows.From(before);
        state.Publish(current => current.WithSidePreSwitchWindows(side, windows) with
        {
            HandOffBanner = inTransitBanner is null ? null : current.HandOffBanner ?? inTransitBanner,
        });
    }

    private static Result<TargetId, string> ParseTarget(string machine, string side)
    {
        Result<MachineId, string> parsedMachine = MachineId.Parse(machine);
        if (parsedMachine.IsFailure)
        {
            return Result<TargetId, string>.Failure(parsedMachine.Error);
        }

        return SideName.IsValidSegment(side)
            ? Result<TargetId, string>.Success(new TargetId(parsedMachine.Value, new SideName(side)))
            : Result<TargetId, string>.Failure("invalid side name");
    }

    private static Result<RemotePeerConfiguration, IResult> AuthorizedPeer(IServiceProvider services, TargetId target)
    {
        RemotePeerConfiguration? peer = services.GetRequiredService<RemotePeerRegistry>().ForMachine(target.Machine);
        if (peer is null)
        {
            return Result<RemotePeerConfiguration, IResult>.Failure(
                Results.NotFound(new { error = "unknown remote peer '" + target.Machine.Value + "'" }));
        }

        PeerTelemetrySnapshot? telemetry = services.GetRequiredService<PeerTelemetryCache>().TryGet(peer.Machine);
        return peer.Policy.IsOutboundSideAuthorized(target.Side, telemetry?.Sides.Select(static s => s.Side))
            ? Result<RemotePeerConfiguration, IResult>.Success(peer)
            : Result<RemotePeerConfiguration, IResult>.Failure(Results.BadRequest(
                new { error = "side '" + target.Side.Value + "' is not configured for remote peer '" + target.Machine.Value + "'" }));
    }

    private static async Task<IResult> HandleRemoteMachineSwitchAsync(
        string machine,
        string side,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        Result<TargetId, string> parsedTarget = ParseTarget(machine, side);
        if (parsedTarget.IsFailure)
        {
            return Results.BadRequest(new { error = parsedTarget.Error });
        }

        TargetId target = parsedTarget.Value;

        Result<AccountEmail, string> parsedEmail = await ReadSwitchEmailAsync(http.Request, cancellationToken);
        if (parsedEmail.IsFailure)
        {
            return Results.BadRequest(new { error = parsedEmail.Error });
        }

        Result<RemotePeerConfiguration, IResult> authorized = AuthorizedPeer(http.RequestServices, target);
        if (authorized.IsFailure)
        {
            return authorized.Error;
        }

        RemoteSideServices services = http.RequestServices.GetRequiredService<RemoteSideServices>();
        return authorized.Value.Policy.Scope == PeerScope.FullOperator
            ? await ExecuteRemoteAsync(target, parsedEmail.Value, services, null, cancellationToken)
            : await HandOffToRemoteAsync(target, parsedEmail.Value, services, null, cancellationToken);
    }

    internal sealed record RemoteSideServices(
        IPeerTransport Transport, TimeProvider Clock, PeerSynchronizer Sync, AppEventBus EventBus,
        QuotaRefreshWorker Worker, QuotaRefresh Refresh, RemotePeerSwitch Switch);

    internal static async Task<IResult> ExecuteRemoteAsync(
        TargetId target, AccountEmail email, RemoteSideServices services, SideSwitchPlan? plan, CancellationToken cancellationToken) =>
        await TryTokenFreeRemoteSwitchAsync(target, email, services, plan, cancellationToken)
        ?? await HandOffToRemoteAsync(target, email, services, plan, cancellationToken);

    private static async Task<IResult> HandOffToRemoteAsync(
        TargetId target, AccountEmail email, RemoteSideServices services, SideSwitchPlan? plan, CancellationToken cancellationToken)
    {
        await services.Worker.PrepareForSwitchAsync(plan?.Automatic == true, cancellationToken);
        Result<Unit, SwitchRefusal> retried = await services.Refresh.RetryPausedLoginAsync(email, cancellationToken);
        if (retried.IsFailure)
        {
            return Refused(retried.Error);
        }

        Result<RemoteSwitchOutcome, SwitchRefusal> outcome =
            await services.Switch.SwitchToAsync(target, email, plan?.PreviousAccount, cancellationToken);
        if (outcome.IsSuccess)
        {
            services.EventBus.PublishSwitch(plan?.Trigger, new JsonObject
            {
                ["scope"] = "remote",
                ["machine"] = outcome.Value.Target.Machine.Value,
                ["side"] = outcome.Value.Target.Side.Value,
                ["account"] = outcome.Value.Now.Value,
                ["previousAccount"] = outcome.Value.ParkedAs?.Value,
            });
        }

        return outcome.Match(
            static done => Results.Ok(new RemoteSideSwitchView(
                done.Target.Machine.Value,
                done.Target.Side.Value,
                done.Now.Value,
                done.ParkedAs?.Value,
                done.At,
                done.VersionDrift)),
            static refusal => Refused(refusal));
    }

    private static async Task<IResult?> TryTokenFreeRemoteSwitchAsync(
        TargetId target,
        AccountEmail email,
        RemoteSideServices services,
        SideSwitchPlan? plan,
        CancellationToken cancellationToken)
    {
        byte[] payload = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["side"] = target.Side.Value,
            ["email"] = email.Value,
            ["expectedCurrentAccount"] = plan?.PreviousAccount?.Value,
            ["automatic"] = plan?.Automatic == true,
        }.ToJsonString());

        Result<PeerTransportResponse, string> response = await services.Transport.SendAsync(
            new PeerTransportRequest(target, "POST /api/peer/remote-switch", payload, services.Clock.GetUtcNow()),
            cancellationToken);
        if (response.IsFailure)
        {
            return Refused(SwitchRefusal.SideOffline);
        }

        int statusCode = response.Value.StatusCode;
        if (statusCode == StatusCodes.Status404NotFound)
        {
            return null;
        }

        JsonObject body = ParseJsonObjectOrEmpty(response.Value.Payload.Span);

        if (IsSingleSlotLeasedCapabilityRefusal(statusCode, body))
        {
            return null;
        }

        if (statusCode is >= 200 and < 300)
        {
            string nowEmail = PeerSyncJson.Text(body, "now") ?? email.Value;
            string? parkedAs = PeerSyncJson.Text(body, "parkedAs");
            DateTimeOffset at = PeerSyncJson.ParseInstant(PeerSyncJson.Text(body, "at")) ?? services.Clock.GetUtcNow();
            await services.Sync.SyncPeerBestEffortAsync(target.Machine, cancellationToken);
            services.EventBus.PublishSwitch(plan?.Trigger, new JsonObject
            {
                ["scope"] = "remote",
                ["machine"] = target.Machine.Value,
                ["side"] = target.Side.Value,
                ["account"] = nowEmail,
                ["previousAccount"] = parkedAs,
            });

            return Results.Ok(new RemoteSideSwitchView(
                target.Machine.Value,
                target.Side.Value,
                nowEmail,
                parkedAs,
                at,
                VersionDrift: null));
        }

        return statusCode == StatusCodes.Status409Conflict && PeerSyncJson.Bool(body, "needsCredentials")
            ? null
            : RemoteFailure(statusCode, body, "remote peer refused switch");
    }

    private static IResult RemoteFailure(int statusCode, JsonObject body, string refusedMessage)
    {
        string? message = PeerSyncJson.Text(body, "message") ?? PeerSyncJson.Text(body, "error");
        return statusCode == StatusCodes.Status409Conflict
            ? Refused(PeerSyncJson.Text(body, "refusal") ?? SwitchRefusal.SideOffline.ToString(), message ?? refusedMessage)
            : Results.Json(
                new SwitchRefusalView(
                    SwitchRefusal.SideOffline.ToString(),
                    message ?? ("remote peer returned HTTP " + statusCode.ToString(CultureInfo.InvariantCulture))),
                statusCode: StatusCodes.Status502BadGateway);
    }

    private static async Task<IResult> HandleRemoteMachineReleaseAsync(
        string machine,
        string side,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        Result<TargetId, string> parsedTarget = ParseTarget(machine, side);
        if (parsedTarget.IsFailure)
        {
            return Results.BadRequest(new { error = parsedTarget.Error });
        }

        TargetId target = parsedTarget.Value;

        Result<RemotePeerConfiguration, IResult> authorized = AuthorizedPeer(http.RequestServices, target);
        if (authorized.IsFailure)
        {
            return authorized.Error;
        }

        RemotePeerConfiguration peer = authorized.Value;

        if (peer.Policy.Scope != PeerScope.FullOperator)
        {
            return Refused("ReleaseUnsupported", "Peer '" + peer.Label + "' does not allow remote control-plane release.");
        }

        FleetRuntimeConfig runtimeConfig = http.RequestServices.GetRequiredService<FleetRuntimeConfig>();
        if (runtimeConfig.SyncPaused)
        {
            return Refused("SyncPaused", "Sync is paused on this machine.");
        }

        if (peer.Paused)
        {
            return Refused("SyncPaused", "Sync is paused for peer '" + peer.Label + "'.");
        }

        IPeerTransport transport = http.RequestServices.GetRequiredService<IPeerTransport>();
        TimeProvider clock = http.RequestServices.GetRequiredService<TimeProvider>();
        PeerSynchronizer syncService = http.RequestServices.GetRequiredService<PeerSynchronizer>();

        byte[] payload = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["side"] = target.Side.Value,
        }.ToJsonString());

        Result<PeerTransportResponse, string> response = await transport.SendAsync(
            new PeerTransportRequest(target, "POST /api/peer/remote-release", payload, clock.GetUtcNow()),
            cancellationToken);
        if (response.IsFailure)
        {
            return Refused(SwitchRefusal.SideOffline);
        }

        int statusCode = response.Value.StatusCode;
        if (statusCode == StatusCodes.Status404NotFound)
        {
            return Refused("ReleaseUnsupported", "Update the remote peer to release sides remotely.");
        }

        JsonObject body = ParseJsonObjectOrEmpty(response.Value.Payload.Span);
        if (statusCode is >= 200 and < 300)
        {
            string? parkedAs = PeerSyncJson.Text(body, "parkedAs");
            DateTimeOffset at = PeerSyncJson.ParseInstant(PeerSyncJson.Text(body, "at")) ?? clock.GetUtcNow();
            await syncService.SyncPeerBestEffortAsync(target.Machine, cancellationToken);
            return Results.Ok(new RemoteSideReleaseView(target.Machine.Value, target.Side.Value, parkedAs, at));
        }

        return RemoteFailure(statusCode, body, "remote peer refused release");
    }

    private static JsonObject ParseJsonObjectOrEmpty(ReadOnlySpan<byte> payload)
    {
        try
        {
            return payload.IsEmpty ? [] : JsonNode.Parse(payload) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static bool IsSingleSlotLeasedCapabilityRefusal(int statusCode, JsonObject body) =>
        statusCode == StatusCodes.Status403Forbidden
        && PeerSyncJson.Text(body, "error") is string error
        && error.Contains(nameof(PeerScope.SingleSlotLeased), StringComparison.Ordinal)
        && error.Contains(nameof(PeerCapability.ControlPlane), StringComparison.Ordinal);

    private static async Task<Result<AccountEmail, string>> ReadSwitchEmailAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        string? emailText = request.Query["email"].FirstOrDefault();
        bool hasBody = request.ContentLength is null or > 0;
        if (hasBody && request.HasJsonContentType())
        {
            try
            {
                string rawBody;
                using (StreamReader reader = new(request.Body, leaveOpen: true))
                {
                    rawBody = await reader.ReadToEndAsync(cancellationToken);
                }

                if (!string.IsNullOrWhiteSpace(rawBody))
                {
                    RemoteSwitchRequestBody? body =
                        JsonSerializer.Deserialize<RemoteSwitchRequestBody>(rawBody, PeerV2Protocol.JsonOptions);
                    if (!string.IsNullOrWhiteSpace(body?.Email))
                    {
                        emailText = body.Email;
                    }
                }
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException)
            {
                return Result<AccountEmail, string>.Failure("invalid switch request body");
            }
        }
        else if (hasBody && !string.IsNullOrWhiteSpace(request.ContentType))
        {
            string rawBody;
            using (StreamReader reader = new(request.Body, leaveOpen: true))
            {
                rawBody = await reader.ReadToEndAsync(cancellationToken);
            }

            if (!string.IsNullOrWhiteSpace(rawBody))
            {
                return Result<AccountEmail, string>.Failure("switch request body must use application/json");
            }
        }

        return AccountEmail.Parse(emailText ?? string.Empty);
    }

    private static IResult View(Result<WslSwitchOutcome, SwitchRefusal> outcome) => outcome.Match(
        static done => Results.Ok(new SideSwitchView(done.Side.Value, done.Now?.Value, done.ParkedAs?.Value, done.At, done.QuarantinedAt, done.LoggedOut?.Value)),
        static refusal => Refused(refusal));

    internal sealed record RemoteSwitchRequestBody(string? Email);

    internal sealed record RemoteSideSwitchView(
        string Machine,
        string Side,
        string Now,
        string? ParkedAs,
        DateTimeOffset At,
        string? VersionDrift = null);

    internal sealed record RemoteSideReleaseView(
        string Machine,
        string Side,
        string? ParkedAs,
        DateTimeOffset At);

    internal sealed record SideSwitchView(string Side, string? Now, string? ParkedAs, DateTimeOffset At, string? QuarantinedAt = null, string? LoggedOut = null);

    internal sealed record SideStateView(string Side, bool Online, string? LiveAccount, string Detail, string? VersionDrift = null);
}
