using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Security;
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
    private static readonly TimeSpan _sseKeepaliveInterval = TimeSpan.FromSeconds(25);

    internal sealed record EventStreamServices(AppEventBus EventBus, TimeProvider Clock, IHostApplicationLifetime Lifetime);

    internal static async Task HandleEventsSseAsync(
        HttpContext http,
        int? replay,
        [AsParameters] EventStreamServices services,
        CancellationToken cancellationToken)
    {
        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";

        using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, services.Lifetime.ApplicationStopping);
        CancellationToken effectiveToken = stopCts.Token;

        string? lastEventIdRaw = http.Request.Headers["Last-Event-ID"].FirstOrDefault();
        LastEvent? lastEvent = TryParseLastEventId(lastEventIdRaw, out string? epoch, out long sequence) ? new LastEvent(epoch, sequence) : null;

        using AppEventBus.EventSubscription subscription = services.EventBus.Subscribe();
        EventStreamWriter stream = new(http.Response, services.EventBus, services.Clock);
        if (await stream.ReplayRecentAsync(subscription.StartSequence, lastEvent, replay, effectiveToken) is not long lastSentSequence)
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

                lastSentSequence = await stream.WriteUnseenEventsAsync(subscription, lastSentSequence, effectiveToken);
            }
            catch (OperationCanceledException) when (!effectiveToken.IsCancellationRequested)
            {
                try
                {
                    await stream.WriteCommentAsync("keepalive", effectiveToken);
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

    internal sealed record MachineRefreshServices(
        FleetRuntimeConfig RuntimeConfig,
        RemotePeerRegistry RemotePeers,
        IPeerTransport PeerTransport,
        TimeProvider Clock);

    internal sealed record MachineRefreshQuery(bool? Wait, string? Email);

    private static async Task<IResult> HandleMachineRefreshAsync(
        string machine,
        [AsParameters] MachineRefreshQuery query,
        HttpContext http,
        [AsParameters] MachineRefreshServices services,
        CancellationToken cancellationToken)
    {
        if (MachineRefusal(machine, services.RuntimeConfig, services.RemotePeers, out RemotePeerConfiguration? peer) is IResult refusal)
        {
            return refusal;
        }

        (bool wait, string? email) = (query.Wait == true, query.Email);
        if (peer is null)
        {
            if (!string.IsNullOrWhiteSpace(email))
            {
                Result<AccountEmail, string> parsed = AccountEmail.Parse(email);
                return parsed.IsFailure
                    ? Results.BadRequest(new { error = parsed.Error })
                    : await RefreshEndpoints.RefreshAccountAsync(parsed.Value, http.RequestServices, cancellationToken, wait);
            }

            return await RefreshEndpoints.RefreshAllAsync(http.RequestServices, wait, cancellationToken);
        }

        JsonObject payload = new() { ["wait"] = wait };
        if (!string.IsNullOrWhiteSpace(email))
        {
            payload["email"] = email.Trim();
        }

        byte[] bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        Result<PeerTransportResponse, string> response = await services.PeerTransport.SendAsync(
            RequestTo(peer, "POST /api/peer/refresh", bytes, services.Clock.GetUtcNow()),
            cancellationToken);
        if (response.IsFailure)
        {
            return Refused("PeerUnreachable", PeerPayloadSanitizer.SanitizeErrorMessage(response.Error) ?? "peer unreachable");
        }

        string text = Encoding.UTF8.GetString(response.Value.Payload.Span);
        if (string.IsNullOrWhiteSpace(text))
        {
            text = "{}";
        }

        return TryValidatePeerJson(text, out _)
            ? Results.Content(text, "application/json; charset=utf-8", Encoding.UTF8, response.Value.StatusCode)
            : PeerPayloadRejected();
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
}
