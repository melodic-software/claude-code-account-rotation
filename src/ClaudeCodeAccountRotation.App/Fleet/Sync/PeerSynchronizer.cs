using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Fleet.Sync;

internal sealed record PeerLocalTelemetrySources(
    ClaudeStateFile StateFile,
    ICredentialPairStore Pairs,
    ProfileFolderStore Profiles,
    SessionFamilyStore SessionFamilies,
    SharedStoreSlots Slots,
    PeerRegistry LocalPeers,
    SwitchOptions SwitchOptions,
    ApiKeyAutoRotationStateFile AutoRotationState,
    RecoveryFiles Recovery,
    ILoginSessionRunner Logins)
{
    public required CredentialMutationGate Gate { get; init; }

    public required RemoteSwitchJournal RemoteJournal { get; init; }
}

internal sealed record IncomingSyncResult(int StatusCode, JsonObject Body);

internal sealed partial class PeerSynchronizer : IDisposable
{
    internal const int MaxSyncPayloadBytes = 224 * 1024;
    private const int MaxPagesPerSyncPass = 32;
    private const int PayloadHeaderHeadroomBytes = 1024;
    private const int MinPageZeroLaneBudgetBytes = 4096;

    private readonly IPeerTransport _transport;
    private readonly RemotePeerRegistry _peers;
    private readonly FleetRuntimeConfig _runtimeConfig;
    private readonly RosterFile _rosterFile;
    private readonly QuotaState _quota;
    private readonly UsageSnapshotCache _usageCache;
    private readonly PeerTelemetryCache _telemetryCache;
    private readonly PeerSyncCursorStore _cursors;
    private readonly PeerLocalTelemetryBuilder _telemetryBuilder;
    private readonly PeerRemoteHolderReconciler _remoteHolders;
    private readonly TimeProvider _clock;
    private readonly ILogger<PeerSynchronizer> _logger;
    private readonly AppTelemetry? _telemetry;
    private readonly AppEventBus? _eventBus;
    private readonly ConcurrentDictionary<MachineId, SemaphoreSlim> _peerGates = [];

    public PeerSynchronizer(
        PeerMesh mesh,
        PeerSyncStores stores,
        TimeProvider clock,
        ILogger<PeerSynchronizer> logger,
        PeerSyncObservers? observers = null)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        ArgumentNullException.ThrowIfNull(stores);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _transport = mesh.Transport;
        _peers = mesh.Peers;
        _runtimeConfig = mesh.RuntimeConfig;
        _telemetryCache = mesh.Telemetry;
        _rosterFile = stores.RosterFile;
        _quota = stores.Quota;
        _usageCache = stores.UsageCache;
        _cursors = stores.Cursors;
        _telemetryBuilder = new PeerLocalTelemetryBuilder(mesh.RuntimeConfig, stores.RosterFile, stores.Quota, stores.LocalSources, clock);
        _remoteHolders = new PeerRemoteHolderReconciler(stores.LocalSources, clock, logger);
        _clock = clock;
        _logger = logger;
        _telemetry = observers?.Telemetry;
        _eventBus = observers?.EventBus;
    }

    public Task<PeerTelemetrySnapshot> BuildLocalTelemetryAsync(CancellationToken cancellationToken) =>
        _telemetryBuilder.BuildAsync(cancellationToken);

    internal int MaxLaneHistoryBatchBytes { get; init; } = MaxSyncPayloadBytes;

    internal int MaxSyncPayloadBytesOverride { get; init; } = MaxSyncPayloadBytes;

    public async Task<IncomingSyncResult> HandleIncomingSyncAsync(
        AuthenticatedPeerContext caller,
        JsonObject requestBody,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(requestBody);

        if (PeerPayloadSanitizer.ContainsForbiddenSecretKey(requestBody))
        {
            return new IncomingSyncResult(
                400,
                new JsonObject { ["error"] = "sync payload contains forbidden credential material" });
        }

        if (_runtimeConfig.SyncPaused)
        {
            return new IncomingSyncResult(
                409,
                new JsonObject { ["error"] = "sync is paused on this machine", ["syncPaused"] = true });
        }

        if (caller.Peer.Paused)
        {
            return new IncomingSyncResult(
                409,
                new JsonObject { ["error"] = "sync is paused for peer " + caller.Peer.Machine.Value, ["paused"] = true });
        }

        DateTimeOffset now = _clock.GetUtcNow();
        bool changed = await MergeIncomingPayloadAsync(caller.Peer, requestBody, now, cancellationToken);

        DateTimeOffset? wantSince = PeerSyncJson.ParseInstant(PeerSyncJson.Text(requestBody, "wantLaneHistorySince"));
        string? wantAfterKey = PeerSyncJson.Text(requestBody, "wantLaneHistoryAfterKey");
        bool laneHistoryOnly = PeerSyncJson.Bool(requestBody, "laneHistoryOnly");

        (JsonObject responseObj, _) = await BuildSyncPayloadAsync(
            laneHistoryOnly,
            new PeerSyncCursor(OutboundCursor: wantSince, OutboundAfterKey: wantAfterKey),
            cancellationToken);

        if (PeerPayloadSanitizer.ContainsForbiddenSecretKey(responseObj))
        {
            return new IncomingSyncResult(
                500,
                new JsonObject { ["error"] = "local sync response failed sanitization check" });
        }

        if (changed)
        {
            PublishPeerSynced(caller.Peer, pages: 1, direction: "inbound");
        }

        return new IncomingSyncResult(200, responseObj);
    }

    public async Task<IReadOnlyList<PeerSyncOutcome>> SyncAllActivePeersAsync(CancellationToken cancellationToken)
    {
        if (_runtimeConfig.SyncPaused)
        {
            return [];
        }

        List<RemotePeerConfiguration> ordered =
        [
            .. _peers.All.OrderBy(static peer => peer.Machine.Value, StringComparer.Ordinal),
        ];
        if (ordered.Count == 0)
        {
            return [];
        }

        var outcomes = new PeerSyncOutcome[ordered.Count];
        ParallelOptions parallelOptions = new()
        {
            MaxDegreeOfParallelism = 4,
            CancellationToken = cancellationToken,
        };

        await Parallel.ForEachAsync(
            Enumerable.Range(0, ordered.Count),
            parallelOptions,
            async (index, ct) =>
            {
                RemotePeerConfiguration peer = ordered[index];
                outcomes[index] = peer.Paused
                    ? new PeerSyncOutcome(peer.Machine, peer.Label, Synced: false, Skipped: true, PagesExchanged: 0, DurationMs: 0)
                    : await SyncPeerAsync(peer.Machine, ct);
            });

        return outcomes;
    }

    public async Task SyncPeerBestEffortAsync(MachineId machine, CancellationToken cancellationToken)
    {
        try
        {
            _ = await SyncPeerAsync(machine, cancellationToken);
        }
#pragma warning disable CA1031 // Best-effort: a failed sync must not turn a completed remote mutation into an error.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogBestEffortSyncFailed(machine.Value, exception.GetType().Name, exception.Message);
        }
    }

    public async Task<PeerSyncOutcome> SyncPeerAsync(MachineId machine, CancellationToken cancellationToken)
    {
        RemotePeerConfiguration? peer = _peers.ForMachine(machine);
        if (peer is null)
        {
            return new PeerSyncOutcome(machine, machine.Value, Synced: false, Skipped: true, PagesExchanged: 0, DurationMs: 0, Error: "unknown remote peer");
        }

        if (_runtimeConfig.SyncPaused || peer.Paused)
        {
            return new PeerSyncOutcome(peer.Machine, peer.Label, Synced: false, Skipped: true, PagesExchanged: 0, DurationMs: 0);
        }

        SemaphoreSlim gate = _peerGates.GetOrAdd(machine, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        using Activity? activity = _telemetry?.StartActivity("peer.sync");
        activity?.SetTag("peer.machine", peer.Machine.Value);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            if (peer.Policy.Scope == PeerScope.ReadOnlyTelemetry)
            {
                return await SyncReadOnlyTelemetryPeerAsync(peer, stopwatch, cancellationToken);
            }

            if (!PeerScopePolicy.CanSyncWrite(peer.Policy.Scope))
            {
                return new PeerSyncOutcome(peer.Machine, peer.Label, Synced: false, Skipped: true, PagesExchanged: 0, DurationMs: stopwatch.ElapsedMilliseconds);
            }

            (PeerSyncOutcome outcome, bool anyChanged) = await ExchangePagesAsync(peer, stopwatch, cancellationToken);
            if (outcome.Synced && anyChanged)
            {
                PublishPeerSynced(peer, outcome.PagesExchanged, direction: "outbound");
            }

            return outcome;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Background sync must never crash on transient peer errors.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogPeerSyncFailed(peer.Machine.Value, exception.GetType().Name);
            return await RecordSyncFailureAsync(peer, exception.Message, pages: 0, stopwatch, CancellationToken.None);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<(PeerSyncOutcome Outcome, bool Changed)> ExchangePagesAsync(
        RemotePeerConfiguration peer,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        int pages = 0;
        bool hasMore = true;
        bool anyChanged = false;
        while (hasMore && pages < MaxPagesPerSyncPass)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Result<PageExchangeResult, string> exchanged = await ExchangePageAsync(peer, laneHistoryOnly: pages > 0, cancellationToken);
            if (exchanged.IsFailure)
            {
                return (await RecordSyncFailureAsync(peer, exchanged.Error, pages, stopwatch, cancellationToken), anyChanged);
            }

            hasMore = exchanged.Value.HasMore;
            anyChanged |= exchanged.Value.Changed;
            pages++;
        }

        return (
            new PeerSyncOutcome(peer.Machine, peer.Label, Synced: true, Skipped: false, PagesExchanged: pages, DurationMs: stopwatch.ElapsedMilliseconds),
            anyChanged);
    }

    private async Task<Result<PageExchangeResult, string>> ExchangePageAsync(
        RemotePeerConfiguration peer,
        bool laneHistoryOnly,
        CancellationToken cancellationToken)
    {
        PeerSyncCursor cursor = await _cursors.GetAsync(peer.Machine, cancellationToken);
        (JsonObject requestObj, LaneHistoryBatch outboundBatch) = await BuildSyncPayloadAsync(
            laneHistoryOnly,
            cursor,
            cancellationToken);

        if (PeerPayloadSanitizer.ContainsForbiddenSecretKey(requestObj))
        {
            return Result<PageExchangeResult, string>.Failure("outbound sync payload failed sanitization check");
        }

        byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(requestObj);
        if (payloadBytes.Length > PeerRequestAuthenticator.MaxBodyBytes)
        {
            return Result<PageExchangeResult, string>.Failure("outbound sync payload exceeded 256 KiB cap");
        }

        DateTimeOffset? observedNotBefore = await _remoteHolders.CaptureObservationBoundAsync(peer.Machine, cancellationToken);
        Result<JsonObject, string> answered = await PostSyncAsync(peer.Machine, payloadBytes, cancellationToken);
        if (answered.IsFailure)
        {
            return Result<PageExchangeResult, string>.Failure(answered.Error);
        }

        JsonObject responseObj = answered.Value;
        bool changed = await MergeIncomingPayloadAsync(peer, responseObj, _clock.GetUtcNow(), cancellationToken, observedNotBefore);
        await AdvanceCursorsAsync(peer.Machine, outboundBatch, responseObj, cancellationToken);
        bool hasMore = outboundBatch.HasMore || PeerSyncJson.Bool(responseObj, "laneHistoryHasMore");
        return Result<PageExchangeResult, string>.Success(new PageExchangeResult(hasMore, changed));
    }

    private async Task<Result<JsonObject, string>> PostSyncAsync(MachineId machine, byte[] payload, CancellationToken cancellationToken)
    {
        Result<PeerTransportResponse, string> response = await _transport.SendAsync(
            new PeerTransportRequest(new TargetId(machine, SideName.Windows), "POST /api/peer/sync", payload, _clock.GetUtcNow()),
            cancellationToken);
        if (response.IsFailure)
        {
            return Result<JsonObject, string>.Failure(response.Error);
        }

        if (response.Value.StatusCode is < 200 or >= 300)
        {
            return Result<JsonObject, string>.Failure(ExtractErrorMessage(response.Value.Payload.Span, response.Value.StatusCode));
        }

        try
        {
            return JsonNode.Parse(response.Value.Payload.Span) is JsonObject body && !PeerPayloadSanitizer.ContainsForbiddenSecretKey(body)
                ? Result<JsonObject, string>.Success(body)
                : Result<JsonObject, string>.Failure("peer sync response was invalid or contained forbidden credential fields");
        }
        catch (JsonException exception)
        {
            return Result<JsonObject, string>.Failure("invalid JSON response from peer: " + exception.Message);
        }
    }

    private async Task AdvanceCursorsAsync(
        MachineId machine,
        LaneHistoryBatch outboundBatch,
        JsonObject response,
        CancellationToken cancellationToken)
    {
        DateTimeOffset? nextInboundCursor = PeerSyncJson.ParseInstant(PeerSyncJson.Text(response, "laneHistoryCursor"));
        string? nextInboundAfterKey = PeerSyncJson.Text(response, "laneHistoryAfterKey");
        await _cursors.UpdateAsync(
            machine,
            current => new PeerSyncCursor(
                OutboundCursor: outboundBatch.NextCursor ?? current.OutboundCursor,
                OutboundAfterKey: outboundBatch.NextCursor is null ? current.OutboundAfterKey : outboundBatch.NextAfterKey,
                InboundCursor: nextInboundCursor ?? current.InboundCursor,
                InboundAfterKey: nextInboundCursor is null ? current.InboundAfterKey : nextInboundAfterKey),
            cancellationToken);
    }

    public async Task<PeerProbeOutcome> ProbePeerAsync(MachineId machine, CancellationToken cancellationToken) =>
        (await ProbePeerWithChangeAsync(machine, cancellationToken)).Outcome;

    private async Task<(PeerProbeOutcome Outcome, bool TelemetryChanged)> ProbePeerWithChangeAsync(
        MachineId machine,
        CancellationToken cancellationToken)
    {
        RemotePeerConfiguration? peer = _peers.ForMachine(machine);
        if (peer is null)
        {
            return (new PeerProbeOutcome(machine, machine.Value, Reachable: false, StatusCode: null, LatencyMs: 0, AppVersion: null, VersionDrift: false, Error: "unknown remote peer"), false);
        }

        var stopwatch = Stopwatch.StartNew();
        TargetId target = new(peer.Machine, SideName.Windows);
        DateTimeOffset? observedNotBefore = await _remoteHolders.CaptureObservationBoundAsync(peer.Machine, cancellationToken);
        Result<PeerTransportResponse, string> response = await _transport.SendAsync(
            new PeerTransportRequest(target, "GET /api/peer/telemetry", ReadOnlyMemory<byte>.Empty, _clock.GetUtcNow()),
            cancellationToken);

        if (response.IsSuccess && response.Value.StatusCode == 404)
        {
            observedNotBefore = await _remoteHolders.CaptureObservationBoundAsync(peer.Machine, cancellationToken);
            response = await _transport.SendAsync(
                new PeerTransportRequest(target, "GET /api/peer/dashboard", ReadOnlyMemory<byte>.Empty, _clock.GetUtcNow()),
                cancellationToken);
        }

        stopwatch.Stop();
        if (response.IsFailure)
        {
            string? sanitized = PeerPayloadSanitizer.SanitizeErrorMessage(response.Error);
            await RecordOfflineTelemetryAsync(peer, sanitized, cancellationToken);
            return (new PeerProbeOutcome(peer.Machine, peer.Label, Reachable: false, StatusCode: null, LatencyMs: stopwatch.ElapsedMilliseconds, AppVersion: null, VersionDrift: false, Error: sanitized), false);
        }

        int statusCode = response.Value.StatusCode;
        if (statusCode is < 200 or >= 300)
        {
            string? error = PeerPayloadSanitizer.SanitizeErrorMessage(ExtractErrorMessage(response.Value.Payload.Span, statusCode));
            await RecordOfflineTelemetryAsync(peer, error, cancellationToken);
            return (new PeerProbeOutcome(peer.Machine, peer.Label, Reachable: false, StatusCode: statusCode, LatencyMs: stopwatch.ElapsedMilliseconds, AppVersion: null, VersionDrift: false, Error: error), false);
        }

        string? appVersion = null;
        bool telemetryChanged = false;
        try
        {
            if (JsonNode.Parse(response.Value.Payload.Span) is JsonObject obj && !PeerPayloadSanitizer.ContainsForbiddenSecretKey(obj))
            {
                appVersion = PeerSyncJson.Text(obj, "appVersion");
                DateTimeOffset now = _clock.GetUtcNow();
                PeerTelemetrySnapshot? existing = _telemetryCache.TryGet(peer.Machine);
                if (PeerSyncJson.TelemetryFromJson(obj, peer.Machine, peer.Label, now, existing?.LastSyncedAt) is PeerTelemetrySnapshot parsed)
                {
                    telemetryChanged = TelemetryStateChanged(existing, parsed);
                    _ = await _telemetryCache.UpsertAsync(parsed, cancellationToken);
                    if (observedNotBefore is DateTimeOffset bound)
                    {
                        await _remoteHolders.ReconcileAsync(parsed, bound, cancellationToken);
                    }

                    PublishPeerOnlineIfTransitioned(peer, existing, parsed);
                }
            }
        }
        catch (JsonException exception)
        {
            LogProbeResponseParseFailed(peer.Machine.Value, exception.Message);
        }

        bool drift = !string.IsNullOrWhiteSpace(appVersion)
            && !string.Equals(appVersion, AppVersion.Current, StringComparison.Ordinal);
        return (new PeerProbeOutcome(peer.Machine, peer.Label, Reachable: true, StatusCode: statusCode, LatencyMs: stopwatch.ElapsedMilliseconds, AppVersion: appVersion, VersionDrift: drift), telemetryChanged);
    }

    public void Dispose()
    {
        foreach (SemaphoreSlim gate in _peerGates.Values)
        {
            gate.Dispose();
        }

        _peerGates.Clear();
    }

    private async Task<PeerSyncOutcome> SyncReadOnlyTelemetryPeerAsync(
        RemotePeerConfiguration peer,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        (PeerProbeOutcome probe, bool telemetryChanged) = await ProbePeerWithChangeAsync(peer.Machine, cancellationToken);
        if (probe.Reachable && telemetryChanged)
        {
            PublishPeerSynced(peer, pages: 1, direction: "telemetry");
        }

        return new PeerSyncOutcome(
            peer.Machine,
            peer.Label,
            Synced: probe.Reachable,
            Skipped: false,
            PagesExchanged: probe.Reachable ? 1 : 0,
            DurationMs: stopwatch.ElapsedMilliseconds,
            Error: probe.Error);
    }

    private async Task<(JsonObject Payload, LaneHistoryBatch Batch)> BuildSyncPayloadAsync(
        bool laneHistoryOnly,
        PeerSyncCursor cursor,
        CancellationToken cancellationToken)
    {
        (DateTimeOffset? outboundSince, string? outboundAfterKey, DateTimeOffset? wantSince, string? wantAfterKey) = cursor;
        JsonObject payload = new()
        {
            ["protocolVersion"] = ProtocolVersion.Current.Value,
        };

        if (laneHistoryOnly)
        {
            payload["laneHistoryOnly"] = true;
        }
        else
        {
            PeerTelemetrySnapshot localTelemetry = await BuildLocalTelemetryAsync(cancellationToken);
            RosterSnapshot rosterSnapshot = await _rosterFile.ReadSnapshotAsync(cancellationToken);
            IReadOnlyList<UsageSnapshot> usageSnapshots = _quota.AllLatest();

            JsonArray usageArray = [];
            foreach (UsageSnapshot snap in usageSnapshots)
            {
                usageArray.Add(PeerSyncJson.UsageSnapshotToJson(snap));
            }

            payload["telemetry"] = PeerSyncJson.TelemetryToJson(localTelemetry);
            payload["roster"] = RosterFile.SerializeFleetSnapshot(rosterSnapshot);
            payload["usageSnapshots"] = usageArray;
        }

        if (wantSince is not null)
        {
            payload["wantLaneHistorySince"] = PeerSyncJson.FormatInstant(wantSince);
        }

        if (!string.IsNullOrWhiteSpace(wantAfterKey))
        {
            payload["wantLaneHistoryAfterKey"] = wantAfterKey;
        }

        int effectiveCap = Math.Min(MaxSyncPayloadBytesOverride, MaxSyncPayloadBytes);
        int baseBytes = Encoding.UTF8.GetByteCount(payload.ToJsonString()) + PayloadHeaderHeadroomBytes;
        int remainingPageBytes = Math.Max(0, effectiveCap - baseBytes);
        int laneBudget = Math.Min(MaxLaneHistoryBatchBytes, remainingPageBytes);
        LaneHistoryBatch batch;
        if (!laneHistoryOnly && remainingPageBytes < MinPageZeroLaneBudgetBytes)
        {
            LaneHistoryBatch peek = await _rosterFile.History.ReadSinceAsync(
                outboundSince,
                MinPageZeroLaneBudgetBytes,
                cancellationToken,
                outboundAfterKey);
            batch = new LaneHistoryBatch(
                [],
                outboundSince,
                HasMore: peek.Entries.Count > 0 || peek.HasMore,
                EstimatedBytes: 0,
                outboundAfterKey);
        }
        else if (laneBudget >= 256)
        {
            batch = await _rosterFile.History.ReadSinceAsync(outboundSince, laneBudget, cancellationToken, outboundAfterKey);
        }
        else
        {
            batch = new LaneHistoryBatch([], outboundSince, HasMore: false, EstimatedBytes: 0, outboundAfterKey);
        }

        JsonArray historyArray = [];
        foreach (LaneHistoryEntry entry in batch.Entries)
        {
            historyArray.Add(entry.ToJson());
        }

        payload["laneHistory"] = historyArray;
        if (batch.NextCursor is not null)
        {
            payload["laneHistoryCursor"] = PeerSyncJson.FormatInstant(batch.NextCursor);
        }

        if (!string.IsNullOrWhiteSpace(batch.NextAfterKey))
        {
            payload["laneHistoryAfterKey"] = batch.NextAfterKey;
        }

        payload["laneHistoryHasMore"] = batch.HasMore;
        return (payload, batch);
    }

    private async Task<bool> MergeIncomingPayloadAsync(
        RemotePeerConfiguration peer,
        JsonObject payload,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        DateTimeOffset? observedNotBefore = null)
    {
        bool changed = false;

        if (payload["roster"] is JsonObject rosterObj
            && RosterFile.DeserializeFleetSnapshot(rosterObj) is RosterSnapshot remoteRoster)
        {
            changed |= await MergeRosterAsync(peer.Machine, remoteRoster, cancellationToken);
        }

        if (payload["usageSnapshots"] is JsonArray usageArray)
        {
            List<UsageSnapshot> mergedSnapshots = [];
            bool usageChanged = false;
            foreach (UsageSnapshot remoteUsage in usageArray.Select(PeerSyncJson.UsageSnapshotFromJson).OfType<UsageSnapshot>())
            {
                (UsageSnapshot merged, bool updated) = _quota.MergeSnapshotWithStatus(remoteUsage);
                mergedSnapshots.Add(merged);
                usageChanged |= updated;

                cancellationToken.ThrowIfCancellationRequested();
            }

            if (mergedSnapshots.Count > 0)
            {
                _ = await _usageCache.MergeBatchAsync(mergedSnapshots, cancellationToken);
            }

            changed |= usageChanged;
        }

        if (payload["laneHistory"] is JsonArray historyArray)
        {
            List<LaneHistoryEntry> incoming = [.. historyArray.Select(LaneHistoryFile.ParseJson).OfType<LaneHistoryEntry>()];
            if (incoming.Count > 0 && await _rosterFile.History.MergeEntriesAsync(incoming, cancellationToken) > 0)
            {
                changed = true;
            }
        }

        if (payload["telemetry"] is JsonObject telemetryObj
            && PeerSyncJson.TelemetryFromJson(telemetryObj, peer.Machine, peer.Label, now, syncedAt: now) is PeerTelemetrySnapshot snapshot)
        {
            PeerTelemetrySnapshot? existing = _telemetryCache.TryGet(peer.Machine);
            changed |= TelemetryStateChanged(existing, snapshot);
            _ = await _telemetryCache.UpsertAsync(snapshot, cancellationToken);
            if (observedNotBefore is DateTimeOffset bound)
            {
                await _remoteHolders.ReconcileAsync(snapshot, bound, cancellationToken);
            }

            PublishPeerOnlineIfTransitioned(peer, existing, snapshot);
        }

        return changed;
    }

    private async Task<bool> MergeRosterAsync(MachineId machine, RosterSnapshot remoteRoster, CancellationToken cancellationToken)
    {
        try
        {
            return (await _rosterFile.MergeFromPeerAsync(remoteRoster, cancellationToken)).Changed;
        }
        catch (RosterUnreadableException)
        {
            LogRosterNotMerged(machine.Value);
            return false;
        }
    }

    internal static bool TelemetryStateChanged(PeerTelemetrySnapshot? previous, PeerTelemetrySnapshot current)
    {
        if (previous is null)
        {
            return true;
        }

        if (previous.MachineId != current.MachineId
            || !string.Equals(previous.Label, current.Label, StringComparison.Ordinal)
            || previous.Online != current.Online
            || !string.Equals(previous.LastSyncError, current.LastSyncError, StringComparison.Ordinal)
            || !string.Equals(previous.AppVersion, current.AppVersion, StringComparison.Ordinal)
            || previous.ApiKeyAutoRotation != current.ApiKeyAutoRotation)
        {
            return true;
        }

        return !previous.Sides.SequenceEqual(current.Sides)
            || !previous.LoggedInAccounts.SequenceEqual(current.LoggedInAccounts, StringComparer.OrdinalIgnoreCase)
            || !previous.StoredSecretAccounts.SequenceEqual(current.StoredSecretAccounts)
            || !(previous.ParkedPullableAccounts ?? []).SequenceEqual(current.ParkedPullableAccounts ?? [], StringComparer.OrdinalIgnoreCase);
    }

    private readonly record struct PageExchangeResult(bool HasMore, bool Changed);

    private async Task<PeerSyncOutcome> RecordSyncFailureAsync(
        RemotePeerConfiguration peer,
        string? rawError,
        int pages,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        string? sanitized = PeerPayloadSanitizer.SanitizeErrorMessage(rawError) ?? "peer sync failed";
        await RecordOfflineTelemetryAsync(peer, sanitized, cancellationToken);
        return new PeerSyncOutcome(peer.Machine, peer.Label, Synced: false, Skipped: false, PagesExchanged: pages, DurationMs: stopwatch.ElapsedMilliseconds, Error: sanitized);
    }

    private async Task RecordOfflineTelemetryAsync(
        RemotePeerConfiguration peer,
        string? sanitizedError,
        CancellationToken cancellationToken)
    {
        PeerTelemetrySnapshot? existing = _telemetryCache.TryGet(peer.Machine);
        IReadOnlyList<PeerSideTelemetry> offlineSides = existing is { Sides.Count: > 0 }
            ? [.. existing.Sides.Select(MarkSideOffline)]
            : [.. peer.Policy.Sides.Select(static side => new PeerSideTelemetry(
                side.Value,
                Online: false,
                LiveAccount: null,
                AppVersion: null,
                Detail: "offline",
                CanRelease: PeerSideTelemetry.ResolveCanRelease(side.Value, explicitCanRelease: null)))];

        PeerTelemetrySnapshot offline = existing is null
            ? new PeerTelemetrySnapshot(
                peer.Machine,
                peer.Label,
                Online: false,
                LastSeenAt: null,
                LastSyncedAt: null,
                LastSyncError: sanitizedError,
                AppVersion: null,
                Sides: offlineSides,
                LoggedInAccounts: [],
                StoredSecretAccounts: [],
                ApiKeyAutoRotation: null,
                ParkedPullableAccounts: [])
            : existing with
            {
                Label = peer.Label,
                Online = false,
                LastSyncError = sanitizedError,
                Sides = offlineSides,
            };

        _ = await _telemetryCache.UpsertAsync(offline, cancellationToken);
        if (existing is { Online: true } && _eventBus is not null)
        {
            _ = _eventBus.Publish(AppEventTypes.PeerOffline, new JsonObject
            {
                ["machineId"] = peer.Machine.Value,
                ["label"] = peer.Label,
                ["error"] = sanitizedError,
            });
        }
    }

    private void PublishPeerOnlineIfTransitioned(
        RemotePeerConfiguration peer,
        PeerTelemetrySnapshot? previous,
        PeerTelemetrySnapshot current)
    {
        if (!current.Online || previous is { Online: true } || _eventBus is null)
        {
            return;
        }

        _ = _eventBus.Publish(AppEventTypes.PeerOnline, new JsonObject
        {
            ["machineId"] = peer.Machine.Value,
            ["label"] = peer.Label,
        });
    }

    private void PublishPeerSynced(RemotePeerConfiguration peer, int pages, string direction)
    {
        if (_eventBus is null)
        {
            return;
        }

        _ = _eventBus.Publish(AppEventTypes.PeerSynced, new JsonObject
        {
            ["machineId"] = peer.Machine.Value,
            ["label"] = peer.Label,
            ["pages"] = pages,
            ["direction"] = direction,
        });
    }

    private static PeerSideTelemetry MarkSideOffline(PeerSideTelemetry side) => side with
    {
        Online = false,
        Detail = string.IsNullOrWhiteSpace(side.Detail)
            || side.Detail.StartsWith("online", StringComparison.OrdinalIgnoreCase)
            ? "offline"
            : side.Detail,
    };

    private string ExtractErrorMessage(ReadOnlySpan<byte> body, int statusCode)
    {
        if (!body.IsEmpty)
        {
            try
            {
                if (JsonNode.Parse(body) is JsonObject obj && PeerSyncJson.Text(obj, "error") is string error)
                {
                    return error;
                }
            }
            catch (JsonException exception)
            {
                LogErrorBodyParseFailed(statusCode, exception.Message);
            }
        }

        return "peer returned HTTP " + statusCode.ToString(CultureInfo.InvariantCulture);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Peer sync with {Machine} failed unexpectedly ({ExceptionType})")]
    private partial void LogPeerSyncFailed(string machine, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The roster of {Machine} was not merged, because the roster file here cannot be read in full")]
    private partial void LogRosterNotMerged(string machine);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Best-effort peer sync with {Machine} failed ({ExceptionType}): {Detail}")]
    private partial void LogBestEffortSyncFailed(string machine, string exceptionType, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Probe telemetry response from {Machine} could not be parsed as JSON: {Detail}")]
    private partial void LogProbeResponseParseFailed(string machine, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Error response body for HTTP {StatusCode} from peer could not be parsed as JSON: {Detail}")]
    private partial void LogErrorBodyParseFailed(int statusCode, string detail);
}
