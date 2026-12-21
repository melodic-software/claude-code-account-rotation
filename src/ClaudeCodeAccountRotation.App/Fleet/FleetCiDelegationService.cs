using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Http;

namespace ClaudeCodeAccountRotation.App.Fleet;

/// <summary>
/// Smart hybrid CI routing: forwards assign, batch assign, role-check, and
/// kill-switch requests to an online <see cref="PeerScope.FullOperator"/> peer
/// holding the required stored secrets when the local host lacks them (or lacks
/// <c>gh</c>), then triggers an immediate sync so roster and history converge.
/// Always falls back to local execution when local secrets are present or peers
/// are offline — never returning HTTP 503.
/// </summary>
internal sealed class FleetCiDelegationService(
    IPeerTransport transport,
    RemotePeerRegistry peers,
    FleetRuntimeConfig runtimeConfig,
    PeerTelemetryCache telemetryCache,
    PeerSyncService syncService,
    TimeProvider clock)
{
    private readonly ConcurrentDictionary<string, (MachineId Peer, DateTimeOffset CreatedAt)> _delegatedJobs = new(StringComparer.Ordinal);

    public async Task<IResult?> TryDelegateSingleAssignAsync(
        AccountEmail email,
        bool wantToken,
        bool wantKey,
        JsonObject body,
        RosterFile rosterFile,
        ISecretStore store,
        ICiSecretWriter writer,
        IGhApiReader reader,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(rosterFile);
        ArgumentNullException.ThrowIfNull(store);

        if (runtimeConfig.SyncPaused)
        {
            return null;
        }

        Roster roster = await rosterFile.ReadAsync(cancellationToken);
        bool hasLocalGh = reader is not UnavailableGhApiReader && writer is not UnavailableCiSecretWriter;
        if (hasLocalGh && await LocalHasSecretsForRowAsync(roster, store, email, wantToken, wantKey, cancellationToken))
        {
            return null;
        }

        string operation = "POST /api/peer/v2/accounts/" + Uri.EscapeDataString(email.Value) + "/assign";
        foreach (RemotePeerConfiguration targetPeer in FindOnlinePeersWithSecrets([(email, wantToken, wantKey)]))
        {
            if (await ForwardAndSyncAsync(targetPeer.Machine, operation, body, trackAssignJob: false, cancellationToken) is IResult forwarded)
            {
                return forwarded;
            }
        }

        return null;
    }

    public async Task<IResult?> TryDelegateBatchAssignAsync(
        IReadOnlyList<(AccountEmail Account, bool WantToken, bool WantKey)> rows,
        JsonObject body,
        RosterFile rosterFile,
        ISecretStore store,
        ICiSecretWriter writer,
        IGhApiReader reader,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(rosterFile);
        ArgumentNullException.ThrowIfNull(store);

        if (runtimeConfig.SyncPaused || rows.Count == 0)
        {
            return null;
        }

        Roster roster = await rosterFile.ReadAsync(cancellationToken);
        bool hasLocalGh = reader is not UnavailableGhApiReader && writer is not UnavailableCiSecretWriter;
        if (hasLocalGh)
        {
            bool allLocal = true;
            foreach ((AccountEmail account, bool wantToken, bool wantKey) in rows)
            {
                if (!await LocalHasSecretsForRowAsync(roster, store, account, wantToken, wantKey, cancellationToken))
                {
                    allLocal = false;
                    break;
                }
            }

            if (allLocal)
            {
                return null;
            }
        }

        foreach (RemotePeerConfiguration targetPeer in FindOnlinePeersWithSecrets(rows))
        {
            if (await ForwardAndSyncAsync(targetPeer.Machine, "POST /api/peer/v2/assign", body, trackAssignJob: true, cancellationToken) is IResult forwarded)
            {
                return forwarded;
            }
        }

        return null;
    }

    public async Task<IResult?> TryGetDelegatedAssignJobAsync(string jobId, CancellationToken cancellationToken)
    {
        PruneOldJobs();
        if (!_delegatedJobs.TryGetValue(jobId, out (MachineId Peer, DateTimeOffset CreatedAt) tracked))
        {
            return null;
        }

        string operation = "GET /api/peer/v2/assign/" + Uri.EscapeDataString(jobId);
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

        if (parsed is JsonObject obj && obj["done"] is JsonValue doneVal && doneVal.TryGetValue(out bool isDone) && isDone)
        {
            await SyncPeerBestEffortAsync(tracked.Peer, cancellationToken);
        }

        return BuildForwardedResult(response.Value.StatusCode, parsed);
    }

    public async Task<IResult?> TryDelegateRoleCheckAsync(
        JsonObject? body,
        RosterFile rosterFile,
        IGhApiReader reader,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rosterFile);
        if (runtimeConfig.SyncPaused)
        {
            return null;
        }

        Roster roster = await rosterFile.ReadAsync(cancellationToken);
        bool hasLocalGh = reader is not UnavailableGhApiReader;
        if (hasLocalGh && HasAnyLocalStoredSecret(roster))
        {
            return null;
        }

        foreach (RemotePeerConfiguration targetPeer in FindOnlinePeersWithAnyStoredSecret())
        {
            if (await ForwardAndSyncAsync(targetPeer.Machine, "POST /api/peer/v2/roles/check", body ?? [], trackAssignJob: false, cancellationToken) is IResult forwarded)
            {
                return forwarded;
            }
        }

        return null;
    }

    public async Task<IResult?> TryDelegateKillSwitchAsync(
        JsonObject? body,
        RosterFile rosterFile,
        IGhApiReader reader,
        IGhVariableWriter writer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rosterFile);
        if (runtimeConfig.SyncPaused)
        {
            return null;
        }

        Roster roster = await rosterFile.ReadAsync(cancellationToken);
        bool hasLocalGh = reader is not UnavailableGhApiReader && writer is not UnavailableGhVariableWriter;
        if (hasLocalGh && HasAnyLocalStoredSecret(roster))
        {
            return null;
        }

        foreach (RemotePeerConfiguration targetPeer in FindOnlinePeersWithAnyStoredSecret())
        {
            if (await ForwardAndSyncAsync(targetPeer.Machine, "POST /api/peer/v2/kill-switches", body ?? [], trackAssignJob: false, cancellationToken) is IResult forwarded)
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
        CancellationToken cancellationToken)
    {
        byte[] payload = Encoding.UTF8.GetBytes(body.ToJsonString());
        Result<PeerTransportResponse, string> response = await transport.SendAsync(
            new PeerTransportRequest(new TargetId(peerMachine, SideName.Windows), operation, payload, clock.GetUtcNow()),
            cancellationToken);
        if (response.IsFailure)
        {
            return null;
        }

        int statusCode = response.Value.StatusCode;
        if (statusCode is not ((>= 200 and < 300) or 400 or 409 or 422))
        {
            return null;
        }

        JsonNode? parsed = null;
        if (response.Value.Payload.Length > 0)
        {
            if (!TryParseJson(response.Value.Payload.Span, out parsed))
            {
                return null;
            }

            if (PeerPayloadSanitizer.ContainsForbiddenSecretKey(parsed))
            {
                return Results.Json(
                    new { error = "delegated peer response failed sanitization check" },
                    statusCode: StatusCodes.Status502BadGateway);
            }
        }

        string? acceptedJobId = null;
        if (trackAssignJob
            && statusCode == StatusCodes.Status202Accepted
            && parsed is JsonObject acceptedObj
            && PeerSyncJson.Text(acceptedObj, "id") is string jobId)
        {
            PruneOldJobs();
            _delegatedJobs[jobId] = (peerMachine, clock.GetUtcNow());
            acceptedJobId = jobId;
        }

        if (statusCode is >= 200 and < 300)
        {
            await SyncPeerBestEffortAsync(peerMachine, cancellationToken);
        }

        if (acceptedJobId is not null)
        {
            return Results.Accepted("/api/assign/" + Uri.EscapeDataString(acceptedJobId), parsed);
        }

        return BuildForwardedResult(statusCode, parsed);
    }

    private async Task SyncPeerBestEffortAsync(MachineId peerMachine, CancellationToken cancellationToken)
    {
        try
        {
            _ = await syncService.SyncPeerAsync(peerMachine, cancellationToken);
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            _ = exception;
        }
#pragma warning disable CA1031 // Post-delegation sync is best-effort and must not turn a completed CI action into an error.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _ = exception;
        }
    }

    private List<RemotePeerConfiguration> FindOnlinePeersWithSecrets(
        IReadOnlyList<(AccountEmail Account, bool WantToken, bool WantKey)> rows)
    {
        List<RemotePeerConfiguration> matches = [];
        foreach (RemotePeerConfiguration peer in peers.All)
        {
            if (peer.Paused || !PeerScopePolicy.CanMutateControlPlane(peer.Policy.Scope))
            {
                continue;
            }

            PeerTelemetrySnapshot? snapshot = telemetryCache.TryGet(peer.Machine);
            if (snapshot is not { Online: true } || snapshot.StoredSecretAccounts is not { Count: > 0 } stored)
            {
                continue;
            }

            bool coversAll = true;
            foreach ((AccountEmail account, bool wantToken, bool wantKey) in rows)
            {
                PeerStoredSecretSummary? entry = stored.FirstOrDefault(
                    item => string.Equals(item.Email, account.Value, StringComparison.OrdinalIgnoreCase));
                if (entry is null
                    || (wantToken && !entry.HasCiToken)
                    || (wantKey && !entry.HasConsoleApiKey))
                {
                    coversAll = false;
                    break;
                }
            }

            if (coversAll)
            {
                matches.Add(peer);
            }
        }

        return matches;
    }

    private List<RemotePeerConfiguration> FindOnlinePeersWithAnyStoredSecret()
    {
        List<RemotePeerConfiguration> matches = [];
        foreach (RemotePeerConfiguration peer in peers.All)
        {
            if (peer.Paused || !PeerScopePolicy.CanMutateControlPlane(peer.Policy.Scope))
            {
                continue;
            }

            PeerTelemetrySnapshot? snapshot = telemetryCache.TryGet(peer.Machine);
            if (snapshot is { Online: true } && snapshot.StoredSecretAccounts is { Count: > 0 })
            {
                matches.Add(peer);
            }
        }

        return matches;
    }

    private static async Task<bool> LocalHasSecretsForRowAsync(
        Roster roster,
        ISecretStore store,
        AccountEmail email,
        bool wantToken,
        bool wantKey,
        CancellationToken cancellationToken)
    {
        RosterEntry? entry = roster.Find(email);
        if (entry is null)
        {
            return false;
        }

        if (wantToken)
        {
            if (entry.CiTokenStoredOn is null)
            {
                return false;
            }

            Result<string?, string> token = await store.ReadAsync(SecretKind.CiToken, email, cancellationToken);
            if (token.IsFailure || string.IsNullOrEmpty(token.Value))
            {
                return false;
            }
        }

        if (wantKey)
        {
            if (entry.ConsoleApiKeySetOn is null)
            {
                return false;
            }

            Result<string?, string> key = await store.ReadAsync(SecretKind.ConsoleApiKey, email, cancellationToken);
            if (key.IsFailure || string.IsNullOrEmpty(key.Value))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasAnyLocalStoredSecret(Roster roster) =>
        roster.Entries.Any(static entry =>
            entry.CiTokenStoredOn is not null
            || entry.ConsoleApiKeySetOn is not null
            || entry.AdminKeySetOn is not null);

    private static bool TryParseJson(ReadOnlySpan<byte> payload, out JsonNode? parsed)
    {
        parsed = null;
        if (payload.IsEmpty)
        {
            return false;
        }

        try
        {
            parsed = JsonNode.Parse(payload);
            return parsed is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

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
