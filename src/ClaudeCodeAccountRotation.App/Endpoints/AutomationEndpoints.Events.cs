using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
                lastSentSequence = await RecoverSequenceGapAsync(response, eventBus, clock, lastSentSequence, cancellationToken);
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

    private static async Task<long> RecoverSequenceGapAsync(
        HttpResponse response,
        AppEventBus eventBus,
        TimeProvider clock,
        long lastSentSequence,
        CancellationToken cancellationToken)
    {
        AppEventBus.EventReplayResult replayResult = eventBus.Since(lastSentSequence, eventBus.Epoch);
        if (replayResult.ResyncRequired)
        {
            await WriteResyncRequiredAsync(response, eventBus, clock, lastSentSequence, replayResult, cancellationToken);
            return replayResult.LatestSequence;
        }

        long updated = lastSentSequence;
        foreach (AppEvent missed in replayResult.Events)
        {
            if (missed.Sequence <= updated)
            {
                continue;
            }

            await WriteSseEventAsync(response, eventBus, missed, cancellationToken);
            updated = missed.Sequence;
        }

        return updated;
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
                AppEventBus.EventReplayResult replayResult = eventBus.Since(lastEvent.Sequence, lastEvent.Epoch);
                if (replayResult.ResyncRequired)
                {
                    await WriteResyncRequiredAsync(response, eventBus, clock, lastEvent.Sequence, replayResult, cancellationToken);
                    return replayResult.LatestSequence;
                }

                long lastReplayed = lastEvent.Sequence;
                foreach (AppEvent past in replayResult.Events)
                {
                    await WriteSseEventAsync(response, eventBus, past, cancellationToken);
                    lastReplayed = Math.Max(lastReplayed, past.Sequence);
                }

                return lastReplayed;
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
                ["reason"] = replayResult.Reason
                    ?? (lastEventId > replayResult.LatestSequence ? "sequence_reset" : "event_buffer_overflow"),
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
        if (http.Request.ContentLength is long contentLength && contentLength > MaxStopFailureBodyBytes)
        {
            return Results.Json(
                new { error = "stop-failure payload exceeds 16 KB limit" },
                statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        (byte[]? rawBytes, bool tooLarge) = await ObservabilityEndpoints.ReadBoundedBodyAsync(
            http.Request.Body,
            MaxStopFailureBodyBytes,
            cancellationToken);
        if (tooLarge)
        {
            return Results.Json(
                new { error = "stop-failure payload exceeds 16 KB limit" },
                statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        if (rawBytes is null || rawBytes.Length == 0)
        {
            return Results.BadRequest(new { error = "request body must be a JSON object" });
        }

        JsonObject? body;
        try
        {
            body = JsonNode.Parse(Encoding.UTF8.GetString(rawBytes)) as JsonObject;
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "request body must be a JSON object" });
        }

        if (body is null)
        {
            return Results.BadRequest(new { error = "request body must be a JSON object" });
        }

        string sessionId = ReadString(body, "session_id") ?? ReadString(body, "sessionId") ?? string.Empty;
        string errorType = ReadString(body, "error_type") ?? ReadString(body, "errorType") ?? "unknown";
        int interruptedSubagents = ReadInt(body, "interrupted_subagents") ?? ReadInt(body, "interruptedSubagents") ?? 0;
        string timestamp = ReadString(body, "timestamp") ?? clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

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
        string normalized = machine.Trim();
        string localId = services.RuntimeConfig.Machine.Id.Value;

        if (string.Equals(normalized, "local", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, localId, StringComparison.OrdinalIgnoreCase))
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

        RemotePeerConfiguration? peer = services.RemotePeers.All.FirstOrDefault(p =>
            string.Equals(p.Machine.Value, normalized, StringComparison.OrdinalIgnoreCase));
        if (peer is null)
        {
            return Results.NotFound(new { error = "unknown machine '" + normalized + "'" });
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
