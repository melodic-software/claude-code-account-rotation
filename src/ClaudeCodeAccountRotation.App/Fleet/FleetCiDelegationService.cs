using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Fleet;

internal sealed record LocalCiAccess(RosterFile RosterFile, ISecretStore Store, ICiSecretWriter Writer, IGhApiReader Reader)
{
    public bool HasGitHub => Reader is not UnavailableGhApiReader && Writer is not UnavailableCiSecretWriter;
}

internal sealed partial class FleetCiDelegationService(
    IPeerTransport transport,
    RemotePeerRegistry peers,
    FleetRuntimeConfig runtimeConfig,
    PeerTelemetryCache telemetryCache,
    PeerSyncService syncService,
    TimeProvider clock,
    ILogger<FleetCiDelegationService>? logger = null)
{
    private readonly ILogger<FleetCiDelegationService> _logger = logger ?? NullLogger<FleetCiDelegationService>.Instance;
    private readonly ConcurrentDictionary<string, (MachineId Peer, DateTimeOffset CreatedAt)> _delegatedJobs = new(StringComparer.Ordinal);

    public async Task<IResult?> TryDelegateSingleAssignAsync(
        AccountEmail email,
        bool wantToken,
        bool wantKey,
        JsonObject body,
        LocalCiAccess local,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(local);

        if (runtimeConfig.SyncPaused)
        {
            return null;
        }

        IReadOnlyList<(AccountEmail Account, bool WantToken, bool WantKey)> rows = [(email, wantToken, wantKey)];
        Roster roster = await local.RosterFile.ReadAsync(cancellationToken);
        if (local.HasGitHub && await LocalHasSecretsForAllAsync(roster, local.Store, rows, cancellationToken))
        {
            return null;
        }

        bool isDryRun = IsDryRunBody(body);
        List<(RemotePeerConfiguration Peer, PeerTelemetrySnapshot Snapshot)> withSecrets = FindOnlinePeersWithSecrets(rows);
        if (isDryRun)
        {
            List<RemotePeerConfiguration> dryRunPeers =
            [
                .. withSecrets
                    .Where(static online => SupportsDryRun(online.Snapshot.AppVersion))
                    .Select(static online => online.Peer),
            ];
            if (withSecrets.Count > 0 && dryRunPeers.Count == 0)
            {
                return Results.Json(
                    new
                    {
                        refusal = "DryRunUnsupportedByPeer",
                        message = "Online peer(s) holding these secrets do not report a version supporting dry-run previews.",
                    },
                    statusCode: StatusCodes.Status409Conflict);
            }

            string dryOp = "POST /api/peer/accounts/" + Uri.EscapeDataString(email.Value) + "/assign";
            return await ForwardToFirstAsync(dryRunPeers, dryOp, body, trackAssignJob: false, expectDryRun: true, cancellationToken);
        }

        string operation = "POST /api/peer/accounts/" + Uri.EscapeDataString(email.Value) + "/assign";
        return await ForwardToFirstAsync(
            withSecrets.Select(static online => online.Peer),
            operation,
            body,
            trackAssignJob: false,
            expectDryRun: false,
            cancellationToken);
    }

    public async Task<IResult?> TryDelegateBatchAssignAsync(
        IReadOnlyList<(AccountEmail Account, bool WantToken, bool WantKey)> rows,
        JsonObject body,
        LocalCiAccess local,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(local);

        if (runtimeConfig.SyncPaused || rows.Count == 0)
        {
            return null;
        }

        Roster roster = await local.RosterFile.ReadAsync(cancellationToken);
        if (local.HasGitHub && await LocalHasSecretsForAllAsync(roster, local.Store, rows, cancellationToken))
        {
            return null;
        }

        bool isDryRun = IsDryRunBody(body);
        List<(RemotePeerConfiguration Peer, PeerTelemetrySnapshot Snapshot)> withSecrets = FindOnlinePeersWithSecrets(rows);
        if (isDryRun)
        {
            List<RemotePeerConfiguration> dryRunPeers =
            [
                .. withSecrets
                    .Where(static online => SupportsDryRun(online.Snapshot.AppVersion))
                    .Select(static online => online.Peer),
            ];
            if (withSecrets.Count > 0 && dryRunPeers.Count == 0)
            {
                return Results.Json(
                    new
                    {
                        refusal = "DryRunUnsupportedByPeer",
                        message = "Online peer(s) holding these secrets do not report a version supporting dry-run previews.",
                    },
                    statusCode: StatusCodes.Status409Conflict);
            }

            return await ForwardToFirstAsync(dryRunPeers, "POST /api/peer/assign", body, trackAssignJob: false, expectDryRun: true, cancellationToken);
        }

        return await ForwardToFirstAsync(
            withSecrets.Select(static online => online.Peer),
            "POST /api/peer/assign",
            body,
            trackAssignJob: true,
            expectDryRun: false,
            cancellationToken);
    }

    public async Task<IResult?> TryGetDelegatedAssignJobAsync(string jobId, CancellationToken cancellationToken)
    {
        PruneOldJobs();
        if (!_delegatedJobs.TryGetValue(jobId, out (MachineId Peer, DateTimeOffset CreatedAt) tracked))
        {
            return null;
        }

        string operation = "GET /api/peer/assign/" + Uri.EscapeDataString(jobId);
        Result<PeerTransportResponse, string> response = await transport.SendAsync(
            new PeerTransportRequest(new TargetId(tracked.Peer, SideName.Windows), operation, ReadOnlyMemory<byte>.Empty, clock.GetUtcNow()),
            cancellationToken);
        if (response.IsFailure)
        {
            return null;
        }

        JsonNode? parsed = null;
        if (response.Value.Payload.Length > 0
            && TryParseJson(response.Value.Payload.Span, out parsed)
            && PeerPayloadSanitizer.ContainsForbiddenSecretKey(parsed))
        {
            return Results.Json(
                new { error = "delegated peer response failed sanitization check" },
                statusCode: StatusCodes.Status502BadGateway);
        }

        if (parsed is JsonObject obj && PeerSyncJson.Bool(obj, "done"))
        {
            await syncService.SyncPeerBestEffortAsync(tracked.Peer, cancellationToken);
        }

        return BuildForwardedResult(response.Value.StatusCode, parsed);
    }

    public async Task<IResult?> TryDelegateRoleCheckAsync(
        JsonObject? body,
        IGhApiReader reader,
        CancellationToken cancellationToken)
    {
        if (runtimeConfig.SyncPaused || reader is not UnavailableGhApiReader)
        {
            return null;
        }

        IEnumerable<RemotePeerConfiguration> targets = OnlineFullOperatorPeers().Select(static online => online.Peer);
        return await ForwardToFirstAsync(targets, "POST /api/peer/roles/check", body ?? [], trackAssignJob: false, expectDryRun: false, cancellationToken);
    }

    public async Task<IResult?> TryDelegateKillSwitchAsync(
        JsonObject? body,
        IGhApiReader reader,
        IGhVariableWriter writer,
        CancellationToken cancellationToken)
    {
        if (runtimeConfig.SyncPaused
            || (reader is not UnavailableGhApiReader && writer is not UnavailableGhVariableWriter))
        {
            return null;
        }

        IEnumerable<RemotePeerConfiguration> targets = OnlineFullOperatorPeers().Select(static online => online.Peer);
        return await ForwardToFirstAsync(targets, "POST /api/peer/kill-switches", body ?? [], trackAssignJob: false, expectDryRun: false, cancellationToken);
    }

    private async Task<IResult?> ForwardToFirstAsync(
        IEnumerable<RemotePeerConfiguration> targets,
        string operation,
        JsonObject body,
        bool trackAssignJob,
        bool expectDryRun,
        CancellationToken cancellationToken)
    {
        foreach (RemotePeerConfiguration target in targets)
        {
            if (await ForwardAndSyncAsync(target.Machine, operation, body, trackAssignJob, expectDryRun, cancellationToken) is IResult forwarded)
            {
                return forwarded;
            }
        }

        return null;
    }

    private async Task<IResult?> ForwardAndSyncAsync(
        MachineId peerMachine,
        string operation,
        JsonObject body,
        bool trackAssignJob,
        bool expectDryRun,
        CancellationToken cancellationToken)
    {
        byte[] payload = Encoding.UTF8.GetBytes(body.ToJsonString());
        Result<PeerTransportResponse, string> response = await transport.SendAsync(
            new PeerTransportRequest(new TargetId(peerMachine, SideName.Windows), operation, payload, clock.GetUtcNow()),
            cancellationToken);
        if (response.IsFailure)
        {
            LogDelegatedTransportFailed(peerMachine.Value, operation, response.Error);
            return null;
        }

        int statusCode = response.Value.StatusCode;
        if (statusCode is not ((>= 200 and < 300) or 400 or 409 or 422))
        {
            LogDelegatedUnexpectedStatus(peerMachine.Value, operation, statusCode);
            return null;
        }

        Result<JsonNode?, IResult?> payloadCheck = CheckForwardedPayload(peerMachine, operation, response.Value.Payload);
        if (payloadCheck.IsFailure)
        {
            return payloadCheck.Error;
        }

        JsonNode? parsed = payloadCheck.Value;
        bool succeeded = statusCode is >= 200 and < 300;
        if (expectDryRun && succeeded && !ConfirmsDryRun(parsed))
        {
            return Results.Json(
                new { error = "delegated peer did not confirm dryRun: true" },
                statusCode: StatusCodes.Status502BadGateway);
        }

        string? acceptedJobId = trackAssignJob && statusCode == StatusCodes.Status202Accepted && parsed is JsonObject accepted
            ? PeerSyncJson.Text(accepted, "id")
            : null;
        if (acceptedJobId is not null)
        {
            PruneOldJobs();
            _delegatedJobs[acceptedJobId] = (peerMachine, clock.GetUtcNow());
        }

        if (succeeded)
        {
            await syncService.SyncPeerBestEffortAsync(peerMachine, cancellationToken);
        }

        return acceptedJobId is null
            ? BuildForwardedResult(statusCode, parsed)
            : Results.Accepted("/api/assign/" + Uri.EscapeDataString(acceptedJobId), parsed);
    }

    private Result<JsonNode?, IResult?> CheckForwardedPayload(MachineId peerMachine, string operation, ReadOnlyMemory<byte> payload)
    {
        if (payload.Length == 0)
        {
            return Result<JsonNode?, IResult?>.Success(null);
        }

        if (!TryParseJson(payload.Span, out JsonNode? parsed))
        {
            LogDelegatedMalformedJson(peerMachine.Value, operation);
            return Result<JsonNode?, IResult?>.Failure(null);
        }

        return PeerPayloadSanitizer.ContainsForbiddenSecretKey(parsed)
            ? Result<JsonNode?, IResult?>.Failure(Results.Json(
                new { error = "delegated peer response failed sanitization check" },
                statusCode: StatusCodes.Status502BadGateway))
            : Result<JsonNode?, IResult?>.Success(parsed);
    }

    private static bool ConfirmsDryRun(JsonNode? payload) => payload is JsonObject body && IsDryRunBody(body);

    private List<(RemotePeerConfiguration Peer, PeerTelemetrySnapshot Snapshot)> FindOnlinePeersWithSecrets(
        IReadOnlyList<(AccountEmail Account, bool WantToken, bool WantKey)> rows) =>
        [.. OnlineFullOperatorPeers()
            .Where(online => online.Snapshot.StoredSecretAccounts is { Count: > 0 } stored
                && rows.All(row => stored.FirstOrDefault(item => string.Equals(item.Email, row.Account.Value, StringComparison.OrdinalIgnoreCase)) is { } held
                    && (!row.WantToken || held.HasCiToken)
                    && (!row.WantKey || held.HasConsoleApiKey)))];

    internal static bool SupportsDryRun(string? peerVersion)
    {
        if (string.IsNullOrWhiteSpace(peerVersion)
            || string.Equals(peerVersion, "unknown", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(peerVersion, AppComposition.Version, StringComparison.Ordinal))
        {
            return true;
        }

        return TryParseNumericVersion(peerVersion, out Version? peerParsed)
            && TryParseNumericVersion(AppComposition.Version, out Version? localParsed)
            && peerParsed > localParsed;
    }

    private static bool TryParseNumericVersion(string? raw, out Version? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        int suffix = raw.IndexOfAny(['+', '-']);
        string core = suffix >= 0 ? raw[..suffix] : raw;
        return Version.TryParse(core, out version);
    }

    private static bool IsDryRunBody(JsonObject body) =>
        body["dryRun"] is JsonValue val && val.TryGetValue(out bool flag) && flag;

    private List<(RemotePeerConfiguration Peer, PeerTelemetrySnapshot Snapshot)> OnlineFullOperatorPeers()
    {
        List<(RemotePeerConfiguration, PeerTelemetrySnapshot)> matches = [];
        foreach (RemotePeerConfiguration peer in peers.All)
        {
            if (!peer.Paused
                && PeerScopePolicy.CanMutateControlPlane(peer.Policy.Scope)
                && telemetryCache.TryGet(peer.Machine) is { Online: true } snapshot)
            {
                matches.Add((peer, snapshot));
            }
        }

        return matches;
    }

    private static async Task<bool> LocalHasSecretsForAllAsync(
        Roster roster,
        ISecretStore store,
        IReadOnlyList<(AccountEmail Account, bool WantToken, bool WantKey)> rows,
        CancellationToken cancellationToken)
    {
        foreach ((AccountEmail account, bool wantToken, bool wantKey) in rows)
        {
            if (roster.Find(account) is not RosterEntry entry
                || (wantToken && !await HoldsAsync(store, entry, SecretKind.CiToken, cancellationToken))
                || (wantKey && !await HoldsAsync(store, entry, SecretKind.ConsoleApiKey, cancellationToken)))
            {
                return false;
            }
        }

        return true;
    }

    private static async Task<bool> HoldsAsync(ISecretStore store, RosterEntry entry, SecretKind kind, CancellationToken cancellationToken)
    {
        Result<string?, string> stored = await store.ReadRecordedAsync(entry, kind, cancellationToken);
        return stored.IsSuccess && !string.IsNullOrEmpty(stored.Value);
    }

    private bool TryParseJson(ReadOnlySpan<byte> payload, out JsonNode? parsed)
    {
        parsed = null;
        try
        {
            parsed = JsonNode.Parse(payload);
            return parsed is not null;
        }
        catch (JsonException exception)
        {
            LogJsonParseError(exception.Message);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Delegated CI call {Operation} to peer {Machine} failed: {Error}")]
    private partial void LogDelegatedTransportFailed(string machine, string operation, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Delegated CI call {Operation} to peer {Machine} returned unexpected HTTP {StatusCode}")]
    private partial void LogDelegatedUnexpectedStatus(string machine, string operation, int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Delegated CI call {Operation} to peer {Machine} returned unparsable JSON")]
    private partial void LogDelegatedMalformedJson(string machine, string operation);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to parse JSON payload from delegated peer response: {Detail}")]
    private partial void LogJsonParseError(string detail);

    private static IResult BuildForwardedResult(int statusCode, JsonNode? body) =>
        body is null
            ? Results.StatusCode(statusCode)
            : Results.Json(body, statusCode: statusCode);

    private void PruneOldJobs()
    {
        DateTimeOffset cutoff = clock.GetUtcNow() - TimeSpan.FromMinutes(15);
        foreach (KeyValuePair<string, (MachineId Peer, DateTimeOffset CreatedAt)> entry in _delegatedJobs)
        {
            if (entry.Value.CreatedAt < cutoff)
            {
                _delegatedJobs.TryRemove(entry.Key, out _);
            }
        }
    }
}
