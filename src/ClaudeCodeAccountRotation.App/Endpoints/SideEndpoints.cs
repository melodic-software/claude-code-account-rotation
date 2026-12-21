using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Endpoints;

/// <summary>
/// The other side of this machine, from the Windows page: its switch control,
/// its start control, and one line of side state per configured side.
/// <para>
/// The per-card chips and the figures for a held account are the dashboard's,
/// built from the same <see cref="WslSwitch.ReadSidesAsync"/> read these lines
/// come from, so a card and a side line never disagree about whether a side is
/// up.
/// </para>
/// </summary>
internal static class SideEndpoints
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder mutations = routes.MapGroup("/api").AddEndpointFilter<SameOriginMutationFilter>();

        mutations.MapPost("/sides/{side}/accounts/{email}/switch", static async (
            string side,
            string email,
            // Nullable: a minimal-API `bool` is required, and the ordinary switch sends no query.
            // https://learn.microsoft.com/en-us/aspnet/core/fundamentals/minimal-apis/parameter-binding#optional-parameters
            bool? quarantineForeignFamily,
            WslSwitch coordinator,
            QuotaRefreshWorker worker,
            QuotaRefresh refresh,
            DashboardState state,
            ProfileFolderStore profiles,
            ClaudeStateFile stateFile,
            ICredentialPairStore pairs,
            SharedStoreSlots slots,
            SwitchOptions options,
            RosterFile rosterFile,
            ParkedFamilyHandoffService handoffService,
            PeerSyncTrigger syncTrigger,
            TimeProvider timeProvider,
            ILoggerFactory loggers,
            CancellationToken cancellationToken) =>
        {
            Result<AccountEmail, string> target = AccountEmail.Parse(email);
            if (target.IsFailure)
            {
                return Results.BadRequest(new { error = target.Error });
            }

            await worker.YieldAsync(cancellationToken);

            Result<Unit, SwitchRefusal> retried = await refresh.RetryPausedLoginAsync(target.Value, cancellationToken);
            if (retried.IsFailure)
            {
                return View(Result<WslSwitchOutcome, SwitchRefusal>.Failure(retried.Error));
            }

            SideName named = new(side);
            StatuslineSnapshot? before = (await coordinator.ReadSideAsync(named, cancellationToken)).Usage;
            Result<WslSwitchOutcome, SwitchRefusal> outcome =
                await coordinator.SwitchToAsync(named, target.Value, quarantineForeignFamily == true, cancellationToken);
            if (outcome.IsFailure
                && outcome.Error is SwitchRefusal.TargetHasNoCredentials or SwitchRefusal.NoFreeSessionFamily or SwitchRefusal.HeldByOtherSide
                && (await rosterFile.ReadAsync(cancellationToken)).Find(target.Value) is not null)
            {
                Result<ParkedFamilyPullResult, string> pulled = await handoffService.TryPullFromFleetAsync(target.Value, cancellationToken);
                if (pulled.IsSuccess)
                {
                    outcome = await coordinator.SwitchToAsync(named, target.Value, quarantineForeignFamily == true, cancellationToken);
                }
            }

            if (outcome.IsSuccess || await coordinator.HandOffInFlightAsync(cancellationToken))
            {
                PreSwitchWindows? windows = before is null ? null : new PreSwitchWindows(before.FiveHourResetsAt, before.SevenDayResetsAt);
                state.Publish(current => current.WithSidePreSwitchWindows(named, windows));
                if (outcome.IsSuccess)
                {
                    syncTrigger.NotifyLocalMutation();
                }
            }

            if (outcome.IsFailure && outcome.Error == SwitchRefusal.NoFreeSessionFamily)
            {
                IReadOnlyList<string> holders = await SessionFamilyEndpoints.ReadActiveHolderLabelsAsync(
                    target.Value, profiles, stateFile, pairs, slots, options, timeProvider, loggers, cancellationToken);
                return Results.Json(SwitchRefusalView.Of(outcome.Error, holders), statusCode: StatusCodes.Status409Conflict);
            }

            return View(outcome);
        });

        mutations.MapPost("/sides/{side}/release", static async (
            string side,
            bool? quarantineForeignFamily,
            WslSwitch coordinator,
            PeerSyncTrigger syncTrigger,
            CancellationToken cancellationToken) =>
        {
            Result<WslSwitchOutcome, SwitchRefusal> outcome =
                await coordinator.ReleaseAsync(new SideName(side), quarantineForeignFamily == true, cancellationToken);
            if (outcome.IsSuccess)
            {
                syncTrigger.NotifyLocalMutation();
            }

            return View(outcome);
        });

        mutations.MapPost("/sides/transit/cancel", static async (WslSwitch coordinator, CancellationToken cancellationToken) =>
        {
            Result<string, string> cancelled = await coordinator.CancelAsync(cancellationToken);
            return cancelled.Match(
                static said => Results.Ok(new { cancelled = true, detail = said }),
                static reason => Results.Json(new SwitchRefusalView("CancelUnavailable", reason), statusCode: StatusCodes.Status409Conflict));
        });

        mutations.MapPost("/sides/{side}/start", static async (string side, SideSupervisor supervisor, CancellationToken cancellationToken) =>
        {
            Result<string, string> started = await supervisor.BringUpAsync(new SideName(side), cancellationToken);
            return started.Match(
                static detail => Results.Ok(new { started = true, detail }),
                static reason => Results.Json(new { error = reason }, statusCode: StatusCodes.Status409Conflict));
        });

        mutations.MapPost("/machines/{machine}/sides/{side}/switch", HandleRemoteMachineSwitchAsync);
        mutations.MapPost("/machines/{machine}/sides/{side}/release", HandleRemoteMachineReleaseAsync);

        routes.MapGet("/api/sides", static async (
            WslSwitch coordinator,
            FleetRuntimeConfig runtimeConfig,
            CancellationToken cancellationToken) =>
        {
            _ = await coordinator.ReconcileAsync(cancellationToken);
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

        routes.MapGet("/api/sides/{side}", static async (string side, WslSwitch coordinator, CancellationToken cancellationToken) =>
        {
            _ = await coordinator.ReconcileAsync(cancellationToken);
            WslSideState state = await coordinator.ReadSideAsync(new SideName(side), cancellationToken);
            return Results.Ok(new SideStateView(state.Side.Value, state.Online, state.LiveAccount?.Value, state.Detail, state.VersionDrift));
        });
    }

    private static async Task<IResult> HandleRemoteMachineSwitchAsync(
        string machine,
        string side,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        Result<MachineId, string> parsedMachine = MachineId.Parse(machine);
        if (parsedMachine.IsFailure)
        {
            return Results.BadRequest(new { error = parsedMachine.Error });
        }

        if (!SideName.IsValidSegment(side))
        {
            return Results.BadRequest(new { error = "invalid side name" });
        }

        Result<AccountEmail, string> parsedEmail = await ReadSwitchEmailAsync(http.Request, cancellationToken);
        if (parsedEmail.IsFailure)
        {
            return Results.BadRequest(new { error = parsedEmail.Error });
        }

        RemotePeerRegistry remotePeers = http.RequestServices.GetRequiredService<RemotePeerRegistry>();
        RemotePeerConfiguration? peer = remotePeers.ForMachine(parsedMachine.Value);
        if (peer is null)
        {
            return Results.NotFound(new { error = "unknown remote peer '" + parsedMachine.Value.Value + "'" });
        }

        PeerTelemetryCache telemetryCache = http.RequestServices.GetRequiredService<PeerTelemetryCache>();
        PeerTelemetrySnapshot? telemetry = telemetryCache.TryGet(peer.Machine);
        SideName namedSide = new(side);
        if (!peer.Policy.IsOutboundSideAuthorized(namedSide, telemetry?.Sides.Select(static s => s.Side)))
        {
            return Results.BadRequest(new { error = "side '" + side + "' is not configured for remote peer '" + parsedMachine.Value.Value + "'" });
        }

        QuotaRefreshWorker worker = http.RequestServices.GetRequiredService<QuotaRefreshWorker>();
        QuotaRefresh refresh = http.RequestServices.GetRequiredService<QuotaRefresh>();
        RemotePeerSwitch remoteSwitch = http.RequestServices.GetRequiredService<RemotePeerSwitch>();

        TargetId target = new(parsedMachine.Value, namedSide);
        if (peer.Policy.Scope == PeerScope.FullOperator)
        {
            IResult? tokenFreeResult = await TryTokenFreeRemoteSwitchAsync(
                target,
                parsedEmail.Value,
                http.RequestServices,
                cancellationToken);
            if (tokenFreeResult is not null)
            {
                return tokenFreeResult;
            }
        }

        await worker.YieldAsync(cancellationToken);
        Result<Unit, SwitchRefusal> retried = await refresh.RetryPausedLoginAsync(parsedEmail.Value, cancellationToken);
        if (retried.IsFailure)
        {
            return Results.Json(SwitchRefusalView.Of(retried.Error), statusCode: StatusCodes.Status409Conflict);
        }

        Result<RemoteSwitchOutcome, SwitchRefusal> outcome =
            await remoteSwitch.SwitchToAsync(target, parsedEmail.Value, cancellationToken);
        return outcome.Match(
            static done => Results.Ok(new RemoteSideSwitchView(
                done.Target.Machine.Value,
                done.Target.Side.Value,
                done.Now.Value,
                done.ParkedAs?.Value,
                done.At,
                done.VersionDrift)),
            static refusal => Results.Json(SwitchRefusalView.Of(refusal), statusCode: StatusCodes.Status409Conflict));
    }

    private static async Task<IResult?> TryTokenFreeRemoteSwitchAsync(
        TargetId target,
        AccountEmail email,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        IPeerTransport transport = services.GetRequiredService<IPeerTransport>();
        TimeProvider clock = services.GetRequiredService<TimeProvider>();
        PeerSyncService syncService = services.GetRequiredService<PeerSyncService>();

        byte[] payload = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["side"] = target.Side.Value,
            ["email"] = email.Value,
        }.ToJsonString());

        Result<PeerTransportResponse, string> response = await transport.SendAsync(
            new PeerTransportRequest(target, "POST /api/peer/v2/remote-switch", payload, clock.GetUtcNow()),
            cancellationToken);
        if (response.IsFailure)
        {
            return Results.Json(SwitchRefusalView.Of(SwitchRefusal.SideOffline), statusCode: StatusCodes.Status409Conflict);
        }

        int statusCode = response.Value.StatusCode;
        if (statusCode == StatusCodes.Status404NotFound)
        {
            return null;
        }

        JsonObject? body = TryParseJsonObject(response.Value.Payload.Span);

        if (IsSingleSlotLeasedCapabilityRefusal(statusCode, body))
        {
            return null;
        }

        if (statusCode is >= 200 and < 300)
        {
            string nowEmail = (body is null ? null : PeerSyncJson.Text(body, "now")) ?? email.Value;
            string? parkedAs = body is null ? null : PeerSyncJson.Text(body, "parkedAs");
            DateTimeOffset at = (body is null ? null : PeerSyncJson.ParseInstant(PeerSyncJson.Text(body, "at"))) ?? clock.GetUtcNow();
            await TrySyncPeerAfterMutationAsync(syncService, target.Machine, cancellationToken);

            return Results.Ok(new RemoteSideSwitchView(
                target.Machine.Value,
                target.Side.Value,
                nowEmail,
                parkedAs,
                at,
                VersionDrift: null));
        }

        if (statusCode == StatusCodes.Status409Conflict)
        {
            if (body is not null && PeerSyncJson.Bool(body, "needsCredentials"))
            {
                return null;
            }

            string refusal = (body is null ? null : PeerSyncJson.Text(body, "refusal")) ?? SwitchRefusal.SideOffline.ToString();
            string message = (body is null ? null : PeerSyncJson.Text(body, "message") ?? PeerSyncJson.Text(body, "error"))
                ?? "remote peer refused switch";
            return Results.Json(new SwitchRefusalView(refusal, message), statusCode: StatusCodes.Status409Conflict);
        }

        string failureMessage = (body is null ? null : PeerSyncJson.Text(body, "message") ?? PeerSyncJson.Text(body, "error"))
            ?? ("remote peer returned HTTP " + statusCode.ToString(CultureInfo.InvariantCulture));
        return Results.Json(
            new SwitchRefusalView(SwitchRefusal.SideOffline.ToString(), failureMessage),
            statusCode: StatusCodes.Status502BadGateway);
    }

    private static async Task<IResult> HandleRemoteMachineReleaseAsync(
        string machine,
        string side,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        Result<MachineId, string> parsedMachine = MachineId.Parse(machine);
        if (parsedMachine.IsFailure)
        {
            return Results.BadRequest(new { error = parsedMachine.Error });
        }

        if (!SideName.IsValidSegment(side))
        {
            return Results.BadRequest(new { error = "invalid side name" });
        }

        RemotePeerRegistry remotePeers = http.RequestServices.GetRequiredService<RemotePeerRegistry>();
        RemotePeerConfiguration? peer = remotePeers.ForMachine(parsedMachine.Value);
        if (peer is null)
        {
            return Results.NotFound(new { error = "unknown remote peer '" + parsedMachine.Value.Value + "'" });
        }

        PeerTelemetryCache telemetryCache = http.RequestServices.GetRequiredService<PeerTelemetryCache>();
        PeerTelemetrySnapshot? telemetry = telemetryCache.TryGet(peer.Machine);
        SideName namedSide = new(side);
        if (!peer.Policy.IsOutboundSideAuthorized(namedSide, telemetry?.Sides.Select(static s => s.Side)))
        {
            return Results.BadRequest(new { error = "side '" + side + "' is not configured for remote peer '" + parsedMachine.Value.Value + "'" });
        }

        if (peer.Policy.Scope != PeerScope.FullOperator)
        {
            return Results.Json(
                new SwitchRefusalView(
                    "ReleaseUnsupported",
                    "Peer '" + peer.Label + "' does not allow remote control-plane release."),
                statusCode: StatusCodes.Status409Conflict);
        }

        FleetRuntimeConfig runtimeConfig = http.RequestServices.GetRequiredService<FleetRuntimeConfig>();
        if (runtimeConfig.SyncPaused)
        {
            return Results.Json(
                new SwitchRefusalView("SyncPaused", "Sync is paused on this machine."),
                statusCode: StatusCodes.Status409Conflict);
        }

        if (peer.Paused)
        {
            return Results.Json(
                new SwitchRefusalView("SyncPaused", "Sync is paused for peer '" + peer.Label + "'."),
                statusCode: StatusCodes.Status409Conflict);
        }

        TargetId target = new(parsedMachine.Value, namedSide);
        IPeerTransport transport = http.RequestServices.GetRequiredService<IPeerTransport>();
        TimeProvider clock = http.RequestServices.GetRequiredService<TimeProvider>();
        PeerSyncService syncService = http.RequestServices.GetRequiredService<PeerSyncService>();

        byte[] payload = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["side"] = target.Side.Value,
        }.ToJsonString());

        Result<PeerTransportResponse, string> response = await transport.SendAsync(
            new PeerTransportRequest(target, "POST /api/peer/v2/remote-release", payload, clock.GetUtcNow()),
            cancellationToken);
        if (response.IsFailure)
        {
            return Results.Json(SwitchRefusalView.Of(SwitchRefusal.SideOffline), statusCode: StatusCodes.Status409Conflict);
        }

        int statusCode = response.Value.StatusCode;
        if (statusCode == StatusCodes.Status404NotFound)
        {
            return Results.Json(
                new SwitchRefusalView("ReleaseUnsupported", "Update the remote peer to release sides remotely."),
                statusCode: StatusCodes.Status409Conflict);
        }

        JsonObject? body = TryParseJsonObject(response.Value.Payload.Span);
        if (statusCode is >= 200 and < 300)
        {
            string? parkedAs = body is null ? null : PeerSyncJson.Text(body, "parkedAs");
            DateTimeOffset at = (body is null ? null : PeerSyncJson.ParseInstant(PeerSyncJson.Text(body, "at"))) ?? clock.GetUtcNow();
            await TrySyncPeerAfterMutationAsync(syncService, target.Machine, cancellationToken);
            return Results.Ok(new RemoteSideReleaseView(target.Machine.Value, target.Side.Value, parkedAs, at));
        }

        if (statusCode == StatusCodes.Status409Conflict)
        {
            string refusal = (body is null ? null : PeerSyncJson.Text(body, "refusal")) ?? SwitchRefusal.SideOffline.ToString();
            string message = (body is null ? null : PeerSyncJson.Text(body, "message") ?? PeerSyncJson.Text(body, "error"))
                ?? "remote peer refused release";
            return Results.Json(new SwitchRefusalView(refusal, message), statusCode: StatusCodes.Status409Conflict);
        }

        string failureMessage = (body is null ? null : PeerSyncJson.Text(body, "message") ?? PeerSyncJson.Text(body, "error"))
            ?? ("remote peer returned HTTP " + statusCode.ToString(CultureInfo.InvariantCulture));
        return Results.Json(
            new SwitchRefusalView(SwitchRefusal.SideOffline.ToString(), failureMessage),
            statusCode: StatusCodes.Status502BadGateway);
    }

    private static JsonObject? TryParseJsonObject(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(payload) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task TrySyncPeerAfterMutationAsync(
        PeerSyncService syncService,
        MachineId machine,
        CancellationToken cancellationToken)
    {
        try
        {
            _ = await syncService.SyncPeerAsync(machine, cancellationToken);
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            _ = exception;
        }
#pragma warning disable CA1031 // Best-effort immediate telemetry sync after remote control-plane mutation.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _ = exception;
        }
    }

    private static bool IsSingleSlotLeasedCapabilityRefusal(int statusCode, JsonObject? body) =>
        statusCode == StatusCodes.Status403Forbidden
        && body is not null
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

    /// <summary>One answer for both directions: what moved, or the refusal's sentence.</summary>
    private static IResult View(Result<WslSwitchOutcome, SwitchRefusal> outcome) => outcome.Match(
        static done => Results.Ok(new SideSwitchView(done.Side.Value, done.Now?.Value, done.ParkedAs?.Value, done.At, done.QuarantinedAt, done.LoggedOut?.Value)),
        static refusal => Results.Json(SwitchRefusalView.Of(refusal), statusCode: StatusCodes.Status409Conflict));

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

    /// <summary>
    /// What a hand-off moved. <c>Now</c> is null after a release, which leaves
    /// that side holding nothing. <c>QuarantinedAt</c> names a file instead of
    /// an account when the pair that came back was a superseded family the
    /// store may not hold, and <c>ParkedAs</c> is then null. <c>LoggedOut</c>
    /// names the account the CLI on that side had logged out of, which nothing
    /// parked and which now needs a login.
    /// </summary>
    internal sealed record SideSwitchView(string Side, string? Now, string? ParkedAs, DateTimeOffset At, string? QuarantinedAt = null, string? LoggedOut = null);

    internal sealed record SideStateView(string Side, bool Online, string? LiveAccount, string Detail, string? VersionDrift = null);

    internal sealed record SideLineView(
        string Side,
        bool Online,
        string? LiveAccount,
        string Detail,
        bool CanStart,
        string? VersionDrift = null,
        string? MachineLabel = null,
        string? Version = null);
}
