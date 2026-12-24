using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Fleet.Sync;

internal sealed partial class ParkedFamilyHandoffService
{
    private sealed record HandoffTicket(string HandoffId, MachineId SourceMachine, string Email, string Fingerprint);

    private sealed record PullOffer(SealedPeerPayload Credentials, string PayloadSha256, JsonObject? Account);

    private async Task<Result<ParkedFamilyPullResult, string>> TryPullFromPeerAsync(
        RemotePeerConfiguration peer,
        AccountEmail email,
        MachineId? originatingPeer,
        CancellationToken cancellationToken)
    {
        Result<JsonObject, string> answered = await RequestPullAsync(peer.Machine, email, originatingPeer, cancellationToken);
        if (answered.IsFailure)
        {
            return Result<ParkedFamilyPullResult, string>.Failure(answered.Error);
        }

        JsonObject body = answered.Value;
        HandoffTicket ticket = new(
            PeerSyncJson.Text(body, "handoffId") ?? string.Empty,
            peer.Machine,
            email.Value,
            PeerSyncJson.Text(body, "fingerprint") ?? string.Empty);
        Result<PullOffer, string> offer = ReadPullOffer(ticket, body);
        if (offer.IsFailure)
        {
            return await RejectPullAsync(ticket, offer.Error);
        }

        _inFlightHandoffs[ticket.HandoffId] = 0;
        try
        {
            Result<string, string> stagedPath = await QuarantinePulledFamilyAsync(ticket, email, offer.Value, cancellationToken);
            return stagedPath.IsFailure
                ? await RejectPullAsync(ticket, stagedPath.Error)
                : await ConfirmPulledFamilyAsync(
                    peer, email, ticket with { Fingerprint = ticket.Fingerprint.Trim() }, stagedPath.Value, cancellationToken);
        }
        finally
        {
            _inFlightHandoffs.TryRemove(ticket.HandoffId, out _);
        }
    }

    private async Task<Result<JsonObject, string>> RequestPullAsync(
        MachineId source,
        AccountEmail email,
        MachineId? originatingPeer,
        CancellationToken cancellationToken)
    {
        JsonObject requestBody = new() { ["email"] = email.Value };
        if (originatingPeer is MachineId origin)
        {
            requestBody["originatingPeer"] = origin.Value;
        }

        byte[] requestPayload = Encoding.UTF8.GetBytes(requestBody.ToJsonString());
        Result<PeerTransportResponse, string> response = await _transport.SendAsync(
            new PeerTransportRequest(new TargetId(source, SideName.Windows), "POST /api/peer/families/pull", requestPayload, _clock.GetUtcNow()),
            cancellationToken);
        if (response.IsFailure)
        {
            return Result<JsonObject, string>.Failure(response.Error);
        }

        if (!IsSuccessStatus(response.Value))
        {
            return Result<JsonObject, string>.Failure(
                "peer refused family pull with HTTP " + response.Value.StatusCode.ToString(CultureInfo.InvariantCulture));
        }

        try
        {
            return JsonNode.Parse(response.Value.Payload.Span) is JsonObject body
                ? Result<JsonObject, string>.Success(body)
                : Result<JsonObject, string>.Failure("pull response is missing required fields");
        }
        catch (JsonException exception)
        {
            return Result<JsonObject, string>.Failure("invalid pull response: " + exception.Message);
        }
    }

    private static bool IsSuccessStatus(PeerTransportResponse response) => response.StatusCode is >= 200 and < 300;

    private static Result<PullOffer, string> ReadPullOffer(HandoffTicket ticket, JsonObject body)
    {
        PeerV2Protocol.SealedPayloadWire? sealedWire;
        try
        {
            sealedWire = body["sealedCredentials"]?.Deserialize<PeerV2Protocol.SealedPayloadWire>(PeerV2Protocol.JsonOptions);
        }
        catch (JsonException exception)
        {
            return Result<PullOffer, string>.Failure("invalid sealed credentials payload: " + exception.Message);
        }

        return IsValidHandoffId(ticket.HandoffId)
            && !string.IsNullOrWhiteSpace(ticket.Fingerprint)
            && PeerSyncJson.Text(body, "payloadSha256") is string payloadSha256
            && !string.IsNullOrWhiteSpace(payloadSha256)
            && PeerV2Protocol.FromWire(sealedWire) is { IsSuccess: true } credentials
                ? Result<PullOffer, string>.Success(new PullOffer(credentials.Value, payloadSha256, body["account"] as JsonObject))
                : Result<PullOffer, string>.Failure("pull response is missing required fields");
    }

    private async Task<Result<ParkedFamilyPullResult, string>> RejectPullAsync(HandoffTicket ticket, string reason)
    {
        if (IsValidHandoffId(ticket.HandoffId))
        {
            _ = await SendAckAsync(ticket, accepted: false, CancellationToken.None);
        }

        return Result<ParkedFamilyPullResult, string>.Failure(reason);
    }

    private async Task<Result<string, string>> QuarantinePulledFamilyAsync(
        HandoffTicket ticket,
        AccountEmail email,
        PullOffer offer,
        CancellationToken cancellationToken)
    {
        Result<ReadOnlyMemory<byte>, string> unsealed = _crypto.Unseal(
            offer.Credentials, ticket.SourceMachine, PullAad(ticket.HandoffId, ticket.Email, ticket.Fingerprint));
        if (unsealed.IsFailure)
        {
            return Result<string, string>.Failure("could not unseal pulled family: " + unsealed.Error);
        }

        byte[] plaintext = unsealed.Value.ToArray();
        CryptographicOperations.ZeroMemory(MemoryMarshal.AsMemory(unsealed.Value).Span);
        try
        {
            RefreshTokenFingerprint expected = new(ticket.Fingerprint.Trim());
            if (PulledPairProblem(plaintext, offer.PayloadSha256, expected) is string problem)
            {
                return Result<string, string>.Failure(problem);
            }

            Result<Unit, string> lineageCheck = await EnsureLineageNotHeldLocallyAsync(email, expected, cancellationToken);
            if (lineageCheck.IsFailure)
            {
                return Result<string, string>.Failure(lineageCheck.Error);
            }

            Result<string, string> staged = await StagePulledPairAsync(
                ticket.HandoffId, email, plaintext, expected, offer.Account, cancellationToken);
            return staged.IsFailure
                ? staged
                : await RecordUnconfirmedAckAsync(ticket with { Fingerprint = expected.Sha256Hex }, staged.Value);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static string? PulledPairProblem(byte[] plaintext, string payloadSha256, RefreshTokenFingerprint expected)
    {
        string actualSha256 = Convert.ToHexStringLower(SHA256.HashData(plaintext));
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(actualSha256), Encoding.UTF8.GetBytes(payloadSha256.Trim().ToLowerInvariant())))
        {
            return "pulled credential SHA-256 verification failed";
        }

        try
        {
            return JsonNode.Parse(plaintext) is JsonObject credentials
                && CredentialPair.FromJson(credentials) is { IsSuccess: true } pair
                && pair.Value.Fingerprint == expected
                    ? null
                    : "pulled credential fingerprint verification failed";
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            return "pulled credential payload is not valid JSON: " + exception.Message;
        }
    }

    private async Task<Result<string, string>> RecordUnconfirmedAckAsync(HandoffTicket ticket, string stagedPath)
    {
        try
        {
            await WritePendingAckAsync(ticket, stagedPath, confirmed: false, CancellationToken.None);
            return Result<string, string>.Success(stagedPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TryDeleteDirectory(RequesterStagingDirectory(ticket.HandoffId));
            return Result<string, string>.Failure("could not persist pending handoff ack: " + exception.Message);
        }
    }

    private async Task<Result<ParkedFamilyPullResult, string>> ConfirmPulledFamilyAsync(
        RemotePeerConfiguration peer,
        AccountEmail email,
        HandoffTicket ticket,
        string stagedPath,
        CancellationToken cancellationToken)
    {
        Result<PeerTransportResponse, string> acked = await SendAckAsync(ticket, accepted: true, cancellationToken);
        if (acked.IsSuccess && IsSuccessStatus(acked.Value))
        {
            return await InstallPulledFamilyAsync(peer, email, ticket, stagedPath);
        }

        if (acked.IsSuccess && IsTerminalAckRejection(acked.Value))
        {
            TryDeleteDirectory(RequesterStagingDirectory(ticket.HandoffId));
            DeletePendingAck(ticket.HandoffId);
            return Result<ParkedFamilyPullResult, string>.Failure(acked.Value.StatusCode == 409
                ? "handoff expired on source peer before ack; quarantined copy removed to prevent token duplication"
                : "source peer rejected handoff ack with HTTP " + acked.Value.StatusCode.ToString(CultureInfo.InvariantCulture) + "; quarantined copy removed");
        }

        string detail = acked.IsFailure
            ? acked.Error
            : "HTTP " + acked.Value.StatusCode.ToString(CultureInfo.InvariantCulture);
        LogHandoffAckDeferred(email.Value, peer.Machine.Value, ticket.HandoffId, detail);
        return Result<ParkedFamilyPullResult, string>.Failure(
            "handoff ack could not be confirmed by source peer (" + detail + "); pulled family remains quarantined pending reconciliation");
    }

    private async Task<Result<ParkedFamilyPullResult, string>> InstallPulledFamilyAsync(
        RemotePeerConfiguration peer,
        AccountEmail email,
        HandoffTicket ticket,
        string stagedPath)
    {
        await TryMarkPendingAckConfirmedAsync(ticket, stagedPath);

        Result<SessionFamilyId, string> promoted = await PromoteStagedFamilyAsync(
            email,
            RequesterStagingDirectory(ticket.HandoffId),
            new RefreshTokenFingerprint(ticket.Fingerprint),
            CancellationToken.None);
        if (promoted.IsFailure)
        {
            return Result<ParkedFamilyPullResult, string>.Failure(promoted.Error);
        }

        DeletePendingAck(ticket.HandoffId);
        _syncTrigger.NotifyLocalMutation();
        LogParkedFamilyInstalled(email.Value, promoted.Value.Value, peer.Machine.Value, ticket.HandoffId);
        return Result<ParkedFamilyPullResult, string>.Success(
            new ParkedFamilyPullResult(peer.Machine, peer.Label, promoted.Value, ticket.HandoffId));
    }
}
