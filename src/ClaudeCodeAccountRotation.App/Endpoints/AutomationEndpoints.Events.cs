using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using static ClaudeCodeAccountRotation.App.Endpoints.EndpointRefusals;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static partial class AutomationEndpoints
{
    public const int MaxStopFailureBodyBytes = 16 * 1024;
    private static readonly TimeSpan _sseKeepaliveInterval = TimeSpan.FromSeconds(25);

    internal static async Task HandleEventsSseAsync(
        HttpContext http,
        int? replay,
        AppEventBus eventBus,
        TimeProvider clock,
        IHostApplicationLifetime lifetime,
        CancellationToken cancellationToken)
    {
        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";

        using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.ApplicationStopping);
        CancellationToken effectiveToken = stopCts.Token;

        string? lastEventIdRaw = http.Request.Headers["Last-Event-ID"].FirstOrDefault();
        LastEvent? lastEvent = TryParseLastEventId(lastEventIdRaw, out string? epoch, out long sequence) ? new LastEvent(epoch, sequence) : null;

        using AppEventBus.EventSubscription subscription = eventBus.Subscribe();
        if (await ReplayRecentAsync(http.Response, eventBus, clock, subscription.StartSequence, lastEvent, replay, effectiveToken) is not long lastSentSequence)
        {
            return;
        }

        while (!effectiveToken.IsCancellationRequested)
        {
            using var keepaliveCts = CancellationTokenSource.CreateLinkedTokenSource(effectiveToken);
            keepaliveCts.CancelAfter(_sseKeepaliveInterval);
            try
            {
                if (!await subscription.Reader.WaitToReadAsync(keepaliveCts.Token))
                {
                    break;
                }

                lastSentSequence = await WriteUnseenEventsAsync(
                    http.Response,
                    eventBus,
                    clock,
                    subscription,
                    lastSentSequence,
                    effectiveToken);
            }
            catch (OperationCanceledException) when (!effectiveToken.IsCancellationRequested)
            {
                try
                {
                    await WriteSseCommentAsync(http.Response, "keepalive", effectiveToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static async Task<long> WriteUnseenEventsAsync(
        HttpResponse response,
        AppEventBus eventBus,
        TimeProvider clock,
        AppEventBus.EventSubscription subscription,
        long lastSentSequence,
        CancellationToken cancellationToken)
    {
        while (subscription.Reader.TryRead(out AppEvent? evt))
        {
            if (evt.Sequence <= lastSentSequence)
            {
                continue;
            }

            if (evt.Sequence > lastSentSequence + 1)
            {
                lastSentSequence = await ResumeAfterAsync(response, eventBus, clock, new LastEvent(eventBus.Epoch, lastSentSequence), cancellationToken);
                if (evt.Sequence <= lastSentSequence)
                {
                    continue;
                }
            }

            await WriteSseEventAsync(response, eventBus, evt, cancellationToken);
            lastSentSequence = evt.Sequence;
        }

        return lastSentSequence;
    }

    private static async Task<long> ResumeAfterAsync(
        HttpResponse response,
        AppEventBus eventBus,
        TimeProvider clock,
        LastEvent last,
        CancellationToken cancellationToken)
    {
        AppEventBus.EventReplayResult replayResult = eventBus.Since(last.Sequence, last.Epoch);
        if (replayResult.ResyncRequired)
        {
            await WriteResyncRequiredAsync(response, eventBus, clock, last.Sequence, replayResult, cancellationToken);
            return replayResult.LatestSequence;
        }

        long lastSent = last.Sequence;
        foreach (AppEvent missed in replayResult.Events)
        {
            await WriteSseEventAsync(response, eventBus, missed, cancellationToken);
            lastSent = missed.Sequence;
        }

        return lastSent;
    }

    private sealed record LastEvent(string? Epoch, long Sequence);

    private static async Task<long?> ReplayRecentAsync(
        HttpResponse response,
        AppEventBus eventBus,
        TimeProvider clock,
        long startSequence,
        LastEvent? lastEvent,
        int? replay,
        CancellationToken cancellationToken)
    {
        try
        {
            await WriteSseCommentAsync(response, "connected", cancellationToken);

            if (lastEvent is not null)
            {
                return await ResumeAfterAsync(response, eventBus, clock, lastEvent, cancellationToken);
            }

            long lastSent = startSequence;
            IEnumerable<AppEvent> recent = replay is int count and > 0 ? eventBus.Recent(Math.Min(count, 100)) : [];
            foreach (AppEvent past in recent)
            {
                await WriteSseEventAsync(response, eventBus, past, cancellationToken);
                lastSent = Math.Max(lastSent, past.Sequence);
            }

            return lastSent;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private static Task WriteResyncRequiredAsync(
        HttpResponse response,
        AppEventBus eventBus,
        TimeProvider clock,
        long lastEventId,
        AppEventBus.EventReplayResult replayResult,
        CancellationToken cancellationToken)
    {
        AppEvent resync = new(
            replayResult.LatestSequence,
            AppEventTypes.ResyncRequired,
            clock.GetUtcNow(),
            new JsonObject
            {
                ["lastEventId"] = lastEventId,
                ["latestSequence"] = replayResult.LatestSequence,
                ["epoch"] = eventBus.Epoch,
                ["reason"] = replayResult.Reason,
            });
        return WriteSseEventAsync(response, eventBus, resync, cancellationToken);
    }

    private static async Task<IResult> HandleStopFailureAsync(
        HttpContext http,
        AppEventBus eventBus,
        AppTelemetry telemetry,
        DiagnosticsRingBuffer diagnostics,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        Result<JsonObject, IResult> read = await ObservabilityEndpoints.ReadBoundedJsonObjectAsync(
            http.Request,
            MaxStopFailureBodyBytes,
            tooLargeError: "stop-failure payload exceeds 16 KB limit",
            invalidError: "request body must be a JSON object",
            cancellationToken);
        if (read.IsFailure)
        {
            return read.Error;
        }

        JsonObject body = read.Value;
        string sessionId = JsonText.ReadString(body, "session_id") ?? JsonText.ReadString(body, "sessionId") ?? string.Empty;
        string errorType = JsonText.ReadString(body, "error_type") ?? JsonText.ReadString(body, "errorType") ?? "unknown";
        int interruptedSubagents = JsonText.ReadInt(body, "interrupted_subagents") ?? JsonText.ReadInt(body, "interruptedSubagents") ?? 0;
        string timestamp = JsonText.ReadString(body, "timestamp") ?? clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

        telemetry.RecordStopFailure(errorType);
        diagnostics.Record(new DiagnosticEntry(
            clock.GetUtcNow(),
            "warning",
            "StopFailureHook",
            $"Claude Code stop failure ({errorType}) on session '{sessionId}' with {interruptedSubagents.ToString(CultureInfo.InvariantCulture)} interrupted subagent(s).",
            Refusal: "StopFailure"));

        AppEvent published = eventBus.Publish(AppEventTypes.StopFailure, new JsonObject
        {
            ["event"] = AppEventTypes.StopFailure,
            ["session_id"] = sessionId,
            ["error_type"] = errorType,
            ["timestamp"] = timestamp,
            ["interrupted_subagents"] = interruptedSubagents,
        });

        return Results.Ok(new
        {
            accepted = true,
            id = published.Sequence,
            @event = AppEventTypes.StopFailure,
            sessionId,
            errorType,
            interruptedSubagents,
        });
    }

    internal sealed record MachineRefreshServices(
        FleetRuntimeConfig RuntimeConfig,
        RemotePeerRegistry RemotePeers,
        IPeerTransport PeerTransport,
        TimeProvider Clock);

    private static async Task<IResult> HandleMachineRefreshAsync(
        string machine,
        bool? wait,
        string? email,
        HttpContext http,
        [AsParameters] MachineRefreshServices services,
        CancellationToken cancellationToken)
    {
        if (UnknownMachineRefusal(machine, services.RuntimeConfig, services.RemotePeers, out RemotePeerConfiguration? peer) is IResult unknown)
        {
            return unknown;
        }

        if (peer is null)
        {
            if (!string.IsNullOrWhiteSpace(email))
            {
                Result<AccountEmail, string> parsed = AccountEmail.Parse(email);
                return parsed.IsFailure
                    ? Results.BadRequest(new { error = parsed.Error })
                    : await RefreshEndpoints.RefreshAccountAsync(parsed.Value, http.RequestServices, cancellationToken, wait == true);
            }

            return await RefreshEndpoints.RefreshAllAsync(http.RequestServices, wait == true, cancellationToken);
        }

        JsonObject payload = new() { ["wait"] = wait == true };
        if (!string.IsNullOrWhiteSpace(email))
        {
            payload["email"] = email.Trim();
        }

        byte[] bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        Result<PeerTransportResponse, string> response = await services.PeerTransport.SendAsync(
            new PeerTransportRequest(new TargetId(peer.Machine, PeerV2ImportHandler.LocalSideName), "POST /api/peer/refresh", bytes, services.Clock.GetUtcNow()),
            cancellationToken);
        if (response.IsFailure)
        {
            return Refused("PeerUnreachable", response.Error);
        }

        string text = Encoding.UTF8.GetString(response.Value.Payload.Span);
        return Results.Content(
            string.IsNullOrWhiteSpace(text) ? "{}" : text,
            "application/json; charset=utf-8",
            Encoding.UTF8,
            response.Value.StatusCode);
    }

    internal static bool TryParseLastEventId(string? raw, out string? epoch, out long sequence)
    {
        epoch = null;
        sequence = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        int dash = trimmed.IndexOf('-', StringComparison.Ordinal);
        if (dash < 0)
        {
            return long.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out sequence);
        }

        if (dash == 0 || dash == trimmed.Length - 1)
        {
            return false;
        }

        string epochPart = trimmed[..dash];
        string sequencePart = trimmed[(dash + 1)..];
        if (string.IsNullOrWhiteSpace(epochPart)
            || !long.TryParse(sequencePart, NumberStyles.None, CultureInfo.InvariantCulture, out sequence))
        {
            return false;
        }

        epoch = epochPart;
        return true;
    }

    private static async Task WriteSseEventAsync(
        HttpResponse response,
        AppEventBus eventBus,
        AppEvent evt,
        CancellationToken cancellationToken)
    {
        string frame = $"id: {eventBus.FormatEventId(evt.Sequence)}\nevent: {evt.Type}\ndata: {evt.ToJson().ToJsonString()}\n\n";
        await response.WriteAsync(frame, cancellationToken);
        await response.Body.FlushAsync(cancellationToken);
    }

    private static async Task WriteSseCommentAsync(HttpResponse response, string comment, CancellationToken cancellationToken)
    {
        await response.WriteAsync(": " + comment + "\n\n", cancellationToken);
        await response.Body.FlushAsync(cancellationToken);
    }
}
