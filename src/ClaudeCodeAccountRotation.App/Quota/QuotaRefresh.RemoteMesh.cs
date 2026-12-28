using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.Http;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Quota;

internal sealed partial class QuotaRefresh
{
    private async Task<Turn> RemoteMeshReadAsync(
        Candidate candidate,
        RemotePeerConfiguration peer,
        bool sentRead,
        CancellationToken stopping)
    {
        stopping.ThrowIfCancellationRequested();
        if (!_budget.TryReserve(candidate.Email))
        {
            return new Turn(BudgetRefused(candidate.Email));
        }

        if (sentRead)
        {
            await PaceReadAsync(candidate.Email, releaseOnCancel: true, stopping);
        }

        Result<PeerTransportResponse, string> response = await RequestMeshRefreshAsync(candidate, peer.Machine, stopping);
        if (response.IsFailure)
        {
            return MeshPeerUnreachable(candidate.Email, peer, response.Error);
        }

        int statusCode = response.Value.StatusCode;
        JsonObject? body = TryParsePeerRefreshBody(response.Value.Payload.Span, candidate.Email, peer.Machine);
        if (body is not null && PeerPayloadSanitizer.ContainsForbiddenSecretKey(body))
        {
            _budget.Release(candidate.Email);
            LogRemoteMeshRefreshFailed(candidate.Email.Value, peer.Machine.Value, "response failed sanitization check");
            return new Turn(Outcome(RefreshOutcomeKind.ReadFailed, RefreshMessages.ReadFailedMalformed));
        }

        return statusCode switch
        {
            409 => MeshRefusalTurn(candidate.Email, peer, body),
            202 => new Turn(Outcome(RefreshOutcomeKind.HeldElsewhere, RefreshMessages.RemotePeerDetail(peer.Label, "refresh started on peer")), SentRead: true),
            >= 200 and < 300 when body is not null => await MeshAnswerTurnAsync(candidate.Email, peer, body),
            _ => MeshPeerUnreachable(candidate.Email, peer, "HTTP " + statusCode),
        };
    }

    private Task<Result<PeerTransportResponse, string>> RequestMeshRefreshAsync(Candidate candidate, MachineId machine, CancellationToken stopping)
    {
        byte[] payload = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["email"] = candidate.Email.Value,
            ["liveOnly"] = candidate.LiveOnly,
            ["wait"] = true,
        }.ToJsonString());
        return _peerTransport!.SendAsync(
            new PeerTransportRequest(
                new TargetId(machine, SideName.Windows),
                "POST /api/peer/refresh",
                payload,
                _timeProvider.GetUtcNow()),
            stopping);
    }

    private Turn MeshPeerUnreachable(AccountEmail account, RemotePeerConfiguration peer, string reason)
    {
        _budget.Release(account);
        LogRemoteMeshRefreshFailed(account.Value, peer.Machine.Value, reason);
        return new Turn(Outcome(RefreshOutcomeKind.HeldElsewhere, RefreshMessages.RemotePeerUnreachable(peer.Label)));
    }

    private Turn MeshRefusalTurn(AccountEmail account, RemotePeerConfiguration peer, JsonObject? body)
    {
        JsonObject refusal = body ?? [];
        if (string.Equals(PeerSyncJson.Text(refusal, "refusal"), "RateLimited", StringComparison.OrdinalIgnoreCase))
        {
            return RateLimitedTurn(account, ParseRetryAfterSeconds(refusal));
        }

        _budget.Release(account);
        string detail = PeerSyncJson.Text(refusal, "message")
            ?? PeerSyncJson.Text(refusal, "error")
            ?? "refresh already running or paused";
        return new Turn(Outcome(RefreshOutcomeKind.Skipped, RefreshMessages.RemotePeerDetail(peer.Label, detail)));
    }

    private async Task<Turn> MeshAnswerTurnAsync(AccountEmail account, RemotePeerConfiguration peer, JsonObject body)
    {
        if (PeerSyncJson.UsageSnapshotFromJson(body["snapshot"]) is UsageSnapshot remoteSnapshot
            && remoteSnapshot.Account == account)
        {
            UsageSnapshot merged = _state.MergeSnapshot(remoteSnapshot);
            await _cache.MergeAsync(merged, CancellationToken.None);
        }

        if (!Enum.TryParse(PeerSyncJson.Text(body, "outcome"), ignoreCase: true, out RefreshOutcomeKind remoteKind))
        {
            remoteKind = body["snapshot"] is null ? RefreshOutcomeKind.HeldElsewhere : RefreshOutcomeKind.Read;
        }

        return MeshOutcomeTurn(account, peer, remoteKind, body);
    }

    private Turn MeshOutcomeTurn(AccountEmail account, RemotePeerConfiguration peer, RefreshOutcomeKind remoteKind, JsonObject body)
    {
        string? remoteMessage = PeerSyncJson.Text(body, "message");
        DateTimeOffset? remoteRetryAt = PeerSyncJson.ParseInstant(PeerSyncJson.Text(body, "retryAt"));
        switch (remoteKind)
        {
            case RefreshOutcomeKind.Read:
                return new Turn(Outcome(RefreshOutcomeKind.Read, RefreshMessages.ReadByRemotePeer(peer.Label)), SentRead: true);

            case RefreshOutcomeKind.RateLimited:
                TimeSpan? retryWait = remoteRetryAt is DateTimeOffset until ? until - _timeProvider.GetUtcNow() : null;
                return RateLimitedTurn(account, retryWait);

            case RefreshOutcomeKind.SessionWillRefresh:
                _budget.RecordUnauthorized(account);
                return new Turn(
                    Outcome(RefreshOutcomeKind.SessionWillRefresh, RefreshMessages.RemotePeerDetail(peer.Label, remoteMessage ?? RefreshMessages.SessionWillRefresh)),
                    SentRead: true);

            case RefreshOutcomeKind.BudgetRefused:
                return new Turn(Outcome(
                    RefreshOutcomeKind.BudgetRefused,
                    RefreshMessages.RemotePeerDetail(peer.Label, remoteMessage ?? RefreshMessages.BudgetSpent),
                    remoteRetryAt));

            default:
                return new Turn(
                    Outcome(remoteKind, RefreshMessages.RemotePeerDetail(peer.Label, remoteMessage ?? remoteKind.ToString()), remoteRetryAt),
                    SentRead: remoteKind is RefreshOutcomeKind.ReadFailed or RefreshOutcomeKind.TokenRefreshFailed);
        }
    }

    private JsonObject? TryParsePeerRefreshBody(ReadOnlySpan<byte> payload, AccountEmail account, MachineId machine)
    {
        if (payload.IsEmpty)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(payload) as JsonObject;
        }
        catch (JsonException exception)
        {
            LogRemoteMeshRefreshFailed(account.Value, machine.Value, "invalid JSON response (" + exception.Message + ")");
            return null;
        }
    }

    private static TimeSpan? ParseRetryAfterSeconds(JsonObject? body)
    {
        if (body?["retryAfterSeconds"] is not JsonValue value
            || !value.TryGetValue(out double seconds)
            || !double.IsFinite(seconds)
            || seconds <= 0)
        {
            return null;
        }

        double cappedSeconds = Math.Min(seconds, AnthropicEndpoints.MaximumRetryAfter.TotalSeconds);
        return TimeSpan.FromSeconds(cappedSeconds);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "remote mesh refresh of {Account} via {Machine} failed: {Reason}")]
    private partial void LogRemoteMeshRefreshFailed(string account, string machine, string reason);
}
