using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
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

        IReadOnlyList<(AccountEmail Account, bool WantToken, bool WantKey)> rows = [(email, wantToken, wantKey)];
        Roster roster = await rosterFile.ReadAsync(cancellationToken);
        bool hasLocalGh = reader is not UnavailableGhApiReader && writer is not UnavailableCiSecretWriter;
        if (hasLocalGh && await LocalHasSecretsForAllAsync(roster, store, rows, cancellationToken))
        {
            return null;
        }

        string operation = "POST /api/peer/v2/accounts/" + Uri.EscapeDataString(email.Value) + "/assign";
        return await ForwardToFirstAsync(FindOnlinePeersWithSecrets(rows), operation, body, trackAssignJob: false, cancellationToken);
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
        if (hasLocalGh && await LocalHasSecretsForAllAsync(roster, store, rows, cancellationToken))
        {
            return null;
        }

        return await ForwardToFirstAsync(FindOnlinePeersWithSecrets(rows), "POST /api/peer/v2/assign", body, trackAssignJob: true, cancellationToken);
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
        return await ForwardToFirstAsync(targets, "POST /api/peer/v2/roles/check", body ?? [], trackAssignJob: false, cancellationToken);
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
        return await ForwardToFirstAsync(targets, "POST /api/peer/v2/kill-switches", body ?? [], trackAssignJob: false, cancellationToken);
    }

    /// <summary>The first target's answer, trying the next when one gives none; null when none answers.</summary>
    private async Task<IResult?> ForwardToFirstAsync(
        IEnumerable<RemotePeerConfiguration> targets,
        string operation,
        JsonObject body,
        bool trackAssignJob,
        CancellationToken cancellationToken)
    {
        foreach (RemotePeerConfiguration target in targets)
        {
            if (await ForwardAndSyncAsync(target.Machine, operation, body, trackAssignJob, cancellationToken) is IResult forwarded)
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

        string? acceptedJobId = trackAssignJob && statusCode == StatusCodes.Status202Accepted && parsed is JsonObject accepted
            ? PeerSyncJson.Text(accepted, "id")
            : null;
        if (acceptedJobId is not null)
        {
            PruneOldJobs();
            _delegatedJobs[acceptedJobId] = (peerMachine, clock.GetUtcNow());
        }

        if (statusCode is >= 200 and < 300)
        {
            await syncService.SyncPeerBestEffortAsync(peerMachine, cancellationToken);
        }

        return acceptedJobId is not null
            ? Results.Accepted("/api/assign/" + Uri.EscapeDataString(acceptedJobId), parsed)
            : BuildForwardedResult(statusCode, parsed);
    }

    private List<RemotePeerConfiguration> FindOnlinePeersWithSecrets(
        IReadOnlyList<(AccountEmail Account, bool WantToken, bool WantKey)> rows) =>
        [.. OnlineFullOperatorPeers()
            .Where(online => online.Snapshot.StoredSecretAccounts is { Count: > 0 } stored
                && rows.All(row => stored.FirstOrDefault(item => string.Equals(item.Email, row.Account.Value, StringComparison.OrdinalIgnoreCase)) is { } held
                    && (!row.WantToken || held.HasCiToken)
                    && (!row.WantKey || held.HasConsoleApiKey)))
            .Select(static online => online.Peer)];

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

    private static bool TryParseJson(ReadOnlySpan<byte> payload, out JsonNode? parsed)
    {
        parsed = null;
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
