using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Fleet.Sync;

/// <summary>Read-only local state dependencies used to assemble sanitized peer telemetry.</summary>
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
    public CredentialMutationGate? Gate { get; init; }

    public RemoteSwitchJournal? RemoteJournal { get; init; }
}

/// <summary>Result of handling an incoming <c>POST /api/peer/v2/sync</c> request.</summary>
internal sealed record IncomingSyncResult(int StatusCode, JsonObject Body);

/// <summary>
/// Bidirectional peer-to-peer sync engine exchanging fleet-shared roster CRDT
/// state, per-bucket usage snapshots, composite-cursor lane history under the
/// 256 KiB cap, and sanitized live peer telemetry.
/// </summary>
internal sealed partial class PeerSyncService : IDisposable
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
    private readonly PeerLocalTelemetrySources _localSources;
    private readonly TimeProvider _clock;
    private readonly ILogger<PeerSyncService> _logger;
    private readonly AppTelemetry? _telemetry;
    private readonly AppEventBus? _eventBus;
    private readonly ConcurrentDictionary<MachineId, SemaphoreSlim> _peerGates = [];

    public PeerSyncService(
        IPeerTransport transport,
        RemotePeerRegistry peers,
        FleetRuntimeConfig runtimeConfig,
        RosterFile rosterFile,
        QuotaState quota,
        UsageSnapshotCache usageCache,
        PeerTelemetryCache telemetryCache,
        PeerSyncCursorStore cursors,
        PeerLocalTelemetrySources localSources,
        TimeProvider clock,
        ILogger<PeerSyncService> logger,
        AppTelemetry? telemetry = null,
        AppEventBus? eventBus = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(peers);
        ArgumentNullException.ThrowIfNull(runtimeConfig);
        ArgumentNullException.ThrowIfNull(rosterFile);
        ArgumentNullException.ThrowIfNull(quota);
        ArgumentNullException.ThrowIfNull(usageCache);
        ArgumentNullException.ThrowIfNull(telemetryCache);
        ArgumentNullException.ThrowIfNull(cursors);
        ArgumentNullException.ThrowIfNull(localSources);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _transport = transport;
        _peers = peers;
        _runtimeConfig = runtimeConfig;
        _rosterFile = rosterFile;
        _quota = quota;
        _telemetry = telemetry;
        _eventBus = eventBus;
        _usageCache = usageCache;
        _telemetryCache = telemetryCache;
        _cursors = cursors;
        _localSources = localSources;
        _clock = clock;
        _logger = logger;
    }

    internal int MaxLaneHistoryBatchBytes { get; init; } = MaxSyncPayloadBytes;

    internal int MaxSyncPayloadBytesOverride { get; init; } = MaxSyncPayloadBytes;

    public async Task<PeerTelemetrySnapshot> BuildLocalTelemetryAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = _clock.GetUtcNow();
        MachineConfiguration machine = _runtimeConfig.Machine;
        Roster roster = await _rosterFile.ReadAsync(cancellationToken);

        OAuthAccountBlock? stateBlock = await _localSources.StateFile.ReadAccountBlockAsync(cancellationToken);
        CredentialPair? livePair = await _localSources.Pairs.TryReadLiveAsync(cancellationToken);
        LiveOwnerRecord ownerRecord = new(_localSources.SwitchOptions.AppDataDirectory, _clock, NullLogger.Instance);
        LiveOwner? resolvedOwner = livePair is null
            ? null
            : await ownerRecord.ResolveAsync(livePair.Fingerprint, stateBlock, cancellationToken);
        AccountEmail? liveEmail = resolvedOwner?.Email ?? stateBlock?.Email;
        WindowsHold liveHold = await WindowsHoldResolver.ResolveAsync(
            stateBlock,
            livePair?.Fingerprint,
            _localSources.Profiles,
            ownerRecord,
            cancellationToken,
            _localSources.Slots.LocalMachine);

        List<PeerSideTelemetry> sides =
        [
            new PeerSideTelemetry(
                PeerV2ImportHandler.LocalSideName.Value,
                Online: true,
                LiveAccount: liveEmail?.Value,
                AppVersion: AppComposition.Version,
                Detail: liveEmail is null ? "online, holding nothing" : "online",
                CanRelease: false),
        ];

        HashSet<string> loggedIn = new(StringComparer.OrdinalIgnoreCase);
        if (liveEmail is AccountEmail live && livePair is not null)
        {
            loggedIn.Add(live.Value);
        }

        HashSet<RefreshTokenFingerprint> childLiveFingerprints = [];
        foreach (Peer child in _localSources.LocalPeers.All)
        {
            using var childCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            childCts.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                Result<PeerDashboard, string> childView = await child.Instance.ReadDashboardAsync(childCts.Token);
                if (childView.IsSuccess)
                {
                    if (childView.Value.LiveAccount is AccountEmail childLive)
                    {
                        loggedIn.Add(childLive.Value);
                    }

                    if (childView.Value.LiveFingerprint is RefreshTokenFingerprint childFp)
                    {
                        childLiveFingerprints.Add(childFp);
                    }

                    sides.Add(new PeerSideTelemetry(
                        child.Side.Value,
                        Online: true,
                        LiveAccount: childView.Value.LiveAccount?.Value,
                        AppVersion: childView.Value.Version,
                        Detail: childView.Value.LiveAccount is null ? "online, holding nothing" : "online",
                        CanRelease: true));
                }
                else
                {
                    sides.Add(new PeerSideTelemetry(
                        child.Side.Value,
                        Online: false,
                        LiveAccount: null,
                        AppVersion: null,
                        Detail: "offline: " + childView.Error,
                        CanRelease: true));
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                sides.Add(new PeerSideTelemetry(child.Side.Value, Online: false, LiveAccount: null, AppVersion: null, Detail: "offline: timed out", CanRelease: true));
            }
        }

        IReadOnlyList<ParkedProfile> parkedProfiles = await _localSources.Profiles.ListAsync(cancellationToken);
        HashSet<string> parkedPullable = new(StringComparer.OrdinalIgnoreCase);

        HashSet<AccountEmail> candidateEmails = [.. parkedProfiles.Select(static p => p.Email)];
        foreach (RosterEntry entry in roster.Entries)
        {
            candidateEmails.Add(entry.Email);
        }

        SessionFamilySelector.SelectionContext context = new(_localSources.Pairs, _localSources.Recovery, _localSources.Logins, _quota, now);
        foreach (AccountEmail email in candidateEmails)
        {
            string accountFolder = _localSources.Profiles.FolderPathFor(email);
            if (!Directory.Exists(accountFolder))
            {
                continue;
            }

            IReadOnlyList<SessionFamilySlotDetail> slots = await SessionFamilyStore.ReadSlotsAsync(
                email,
                accountFolder,
                liveHold,
                _localSources.Slots,
                cancellationToken);

            foreach (SessionFamilySlotDetail slot in slots)
            {
                if (slot.HasCredentials || slot.EffectiveState is SlotState.HeldHere or SlotState.HeldElsewhere)
                {
                    loggedIn.Add(email.Value);
                }

                if (slot.EffectiveState == SlotState.Parked
                    && slot.HasCredentials
                    && slot.HeldBy is null
                    && !slot.Returning
                    && !_localSources.SessionFamilies.HasTransitFile(slot.SlotPath)
                    && await HolderRecordFile.ReadAsync(slot.SlotPath, cancellationToken) is null)
                {
                    CredentialPair? pair = await _localSources.Pairs.TryReadParkedAsync(slot.SlotPath, cancellationToken);
                    if (pair is not null
                        && livePair?.Fingerprint != pair.Fingerprint
                        && !childLiveFingerprints.Contains(pair.Fingerprint)
                        && await SessionFamilySelector.IsUsableParkedAsync(email, slot.SlotPath, context, cancellationToken))
                    {
                        parkedPullable.Add(email.Value);
                    }
                }
            }
        }

        List<PeerStoredSecretSummary> storedSecrets = [];
        foreach (RosterEntry entry in roster.Entries.OrderBy(static e => e.Email.Value, StringComparer.Ordinal))
        {
            bool hasConsole = entry.ConsoleApiKeySetOn is not null;
            bool hasAdmin = entry.AdminKeySetOn is not null;
            bool hasCiToken = entry.CiTokenStoredOn is not null;
            if (hasConsole || hasAdmin || hasCiToken)
            {
                storedSecrets.Add(new PeerStoredSecretSummary(entry.Email.Value, hasConsole, hasAdmin, hasCiToken));
            }
        }

        PeerApiKeyAutoRotationSummary autoRotation = new(
            _runtimeConfig.ApiKeyAutoRotationEnabled,
            _runtimeConfig.ApiKeyAutoRotationPollIntervalMinutes,
            _localSources.AutoRotationState.Snapshot.LastCheckedAt);

        return new PeerTelemetrySnapshot(
            machine.Id,
            _runtimeConfig.DashboardMachineLabel,
            Online: true,
            LastSeenAt: now,
            LastSyncedAt: now,
            LastSyncError: null,
            AppVersion: AppComposition.Version,
            Sides: sides,
            LoggedInAccounts: [.. loggedIn.Order(StringComparer.OrdinalIgnoreCase)],
            StoredSecretAccounts: storedSecrets,
            ApiKeyAutoRotation: autoRotation,
            ParkedPullableAccounts: [.. parkedPullable.Order(StringComparer.OrdinalIgnoreCase)]);
    }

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
        await MergeIncomingPayloadAsync(caller.Peer, requestBody, now, cancellationToken);

        DateTimeOffset? wantSince = PeerSyncJson.ParseInstant(PeerSyncJson.Text(requestBody, "wantLaneHistorySince"));
        string? wantAfterKey = PeerSyncJson.Text(requestBody, "wantLaneHistoryAfterKey");
        bool laneHistoryOnly = PeerSyncJson.Bool(requestBody, "laneHistoryOnly");

        (JsonObject responseObj, _) = await BuildSyncPayloadAsync(
            laneHistoryOnly,
            outboundSince: wantSince,
            outboundAfterKey: wantAfterKey,
            wantSince: null,
            wantAfterKey: null,
            cancellationToken);

        if (PeerPayloadSanitizer.ContainsForbiddenSecretKey(responseObj))
        {
            return new IncomingSyncResult(
                500,
                new JsonObject { ["error"] = "local sync response failed sanitization check" });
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

    /// <summary>One sync after a mutation already done on <paramref name="machine"/>, whose failure must not fail the mutation.</summary>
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

            int pages = 0;
            for (int page = 0; page < MaxPagesPerSyncPass; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PeerSyncCursor cursor = await _cursors.GetAsync(peer.Machine, cancellationToken);
                (JsonObject requestObj, LaneHistoryBatch outboundBatch) = await BuildSyncPayloadAsync(
                    laneHistoryOnly: page > 0,
                    outboundSince: cursor.OutboundCursor,
                    outboundAfterKey: cursor.OutboundAfterKey,
                    wantSince: cursor.InboundCursor,
                    wantAfterKey: cursor.InboundAfterKey,
                    cancellationToken);

                if (PeerPayloadSanitizer.ContainsForbiddenSecretKey(requestObj))
                {
                    return await RecordSyncFailureAsync(peer, "outbound sync payload failed sanitization check", pages, stopwatch, cancellationToken);
                }

                byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(requestObj);
                if (payloadBytes.Length > PeerRequestAuthenticator.MaxBodyBytes)
                {
                    return await RecordSyncFailureAsync(peer, "outbound sync payload exceeded 256 KiB cap", pages, stopwatch, cancellationToken);
                }

                TargetId target = new(peer.Machine, SideName.Windows);
                DateTimeOffset? observedNotBefore = await CaptureRemoteHolderObservationBoundAsync(peer.Machine, cancellationToken);
                Result<PeerTransportResponse, string> response = await _transport.SendAsync(
                    new PeerTransportRequest(target, "POST /api/peer/v2/sync", payloadBytes, _clock.GetUtcNow()),
                    cancellationToken);
                if (response.IsFailure)
                {
                    return await RecordSyncFailureAsync(peer, response.Error, pages, stopwatch, cancellationToken);
                }

                if (response.Value.StatusCode is < 200 or >= 300)
                {
                    string error = ExtractErrorMessage(response.Value.Payload.Span, response.Value.StatusCode);
                    return await RecordSyncFailureAsync(peer, error, pages, stopwatch, cancellationToken);
                }

                JsonObject? responseObj;
                try
                {
                    responseObj = JsonNode.Parse(response.Value.Payload.Span) as JsonObject;
                }
                catch (JsonException exception)
                {
                    return await RecordSyncFailureAsync(peer, "invalid JSON response from peer: " + exception.Message, pages, stopwatch, cancellationToken);
                }

                if (responseObj is null || PeerPayloadSanitizer.ContainsForbiddenSecretKey(responseObj))
                {
                    return await RecordSyncFailureAsync(peer, "peer sync response was invalid or contained forbidden credential fields", pages, stopwatch, cancellationToken);
                }

                DateTimeOffset now = _clock.GetUtcNow();
                await MergeIncomingPayloadAsync(peer, responseObj, now, cancellationToken, observedNotBefore);

                DateTimeOffset? nextInboundCursor = PeerSyncJson.ParseInstant(PeerSyncJson.Text(responseObj, "laneHistoryCursor"));
                string? nextInboundAfterKey = PeerSyncJson.Text(responseObj, "laneHistoryAfterKey");
                bool inboundHasMore = PeerSyncJson.Bool(responseObj, "laneHistoryHasMore");

                await _cursors.UpdateAsync(
                    peer.Machine,
                    current => new PeerSyncCursor(
                        OutboundCursor: outboundBatch.NextCursor ?? current.OutboundCursor,
                        OutboundAfterKey: outboundBatch.NextCursor is null ? current.OutboundAfterKey : outboundBatch.NextAfterKey,
                        InboundCursor: nextInboundCursor ?? current.InboundCursor,
                        InboundAfterKey: nextInboundCursor is null ? current.InboundAfterKey : nextInboundAfterKey),
                    cancellationToken);

                pages++;
                if (!outboundBatch.HasMore && !inboundHasMore)
                {
                    break;
                }
            }

            return new PeerSyncOutcome(peer.Machine, peer.Label, Synced: true, Skipped: false, PagesExchanged: pages, DurationMs: stopwatch.ElapsedMilliseconds);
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

    public async Task<PeerProbeOutcome> ProbePeerAsync(MachineId machine, CancellationToken cancellationToken)
    {
        RemotePeerConfiguration? peer = _peers.ForMachine(machine);
        if (peer is null)
        {
            return new PeerProbeOutcome(machine, machine.Value, Reachable: false, StatusCode: null, LatencyMs: 0, AppVersion: null, VersionDrift: false, Error: "unknown remote peer");
        }

        var stopwatch = Stopwatch.StartNew();
        TargetId target = new(peer.Machine, SideName.Windows);
        DateTimeOffset? observedNotBefore = await CaptureRemoteHolderObservationBoundAsync(peer.Machine, cancellationToken);
        Result<PeerTransportResponse, string> response = await _transport.SendAsync(
            new PeerTransportRequest(target, "GET /api/peer/v2/telemetry", ReadOnlyMemory<byte>.Empty, _clock.GetUtcNow()),
            cancellationToken);

        if (response.IsSuccess && response.Value.StatusCode == 404)
        {
            observedNotBefore = await CaptureRemoteHolderObservationBoundAsync(peer.Machine, cancellationToken);
            response = await _transport.SendAsync(
                new PeerTransportRequest(target, "GET /api/peer/v2/dashboard", ReadOnlyMemory<byte>.Empty, _clock.GetUtcNow()),
                cancellationToken);
        }

        stopwatch.Stop();
        if (response.IsFailure)
        {
            string? sanitized = PeerPayloadSanitizer.SanitizeErrorMessage(response.Error);
            await RecordOfflineTelemetryAsync(peer, sanitized, cancellationToken);
            return new PeerProbeOutcome(peer.Machine, peer.Label, Reachable: false, StatusCode: null, LatencyMs: stopwatch.ElapsedMilliseconds, AppVersion: null, VersionDrift: false, Error: sanitized);
        }

        int statusCode = response.Value.StatusCode;
        if (statusCode is < 200 or >= 300)
        {
            string? error = PeerPayloadSanitizer.SanitizeErrorMessage(ExtractErrorMessage(response.Value.Payload.Span, statusCode));
            await RecordOfflineTelemetryAsync(peer, error, cancellationToken);
            return new PeerProbeOutcome(peer.Machine, peer.Label, Reachable: false, StatusCode: statusCode, LatencyMs: stopwatch.ElapsedMilliseconds, AppVersion: null, VersionDrift: false, Error: error);
        }

        string? appVersion = null;
        try
        {
            if (JsonNode.Parse(response.Value.Payload.Span) is JsonObject obj && !PeerPayloadSanitizer.ContainsForbiddenSecretKey(obj))
            {
                appVersion = PeerSyncJson.Text(obj, "appVersion");
                DateTimeOffset now = _clock.GetUtcNow();
                PeerTelemetrySnapshot? existing = _telemetryCache.TryGet(peer.Machine);
                if (PeerSyncJson.TelemetryFromJson(obj, peer.Machine, peer.Label, now, existing?.LastSyncedAt) is PeerTelemetrySnapshot parsed)
                {
                    _ = await _telemetryCache.UpsertAsync(parsed, cancellationToken);
                    if (observedNotBefore is DateTimeOffset bound)
                    {
                        await ReconcileRemoteHoldersAsync(parsed, bound, cancellationToken);
                    }
                }
            }
        }
        catch (JsonException exception)
        {
            LogProbeResponseParseFailed(peer.Machine.Value, exception.Message);
        }

        bool drift = !string.IsNullOrWhiteSpace(appVersion)
            && !string.Equals(appVersion, AppComposition.Version, StringComparison.Ordinal);
        return new PeerProbeOutcome(peer.Machine, peer.Label, Reachable: true, StatusCode: statusCode, LatencyMs: stopwatch.ElapsedMilliseconds, AppVersion: appVersion, VersionDrift: drift);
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
        PeerProbeOutcome probe = await ProbePeerAsync(peer.Machine, cancellationToken);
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
        DateTimeOffset? outboundSince,
        string? outboundAfterKey,
        DateTimeOffset? wantSince,
        string? wantAfterKey,
        CancellationToken cancellationToken)
    {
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

    private async Task MergeIncomingPayloadAsync(
        RemotePeerConfiguration peer,
        JsonObject payload,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        DateTimeOffset? observedNotBefore = null)
    {
        if (payload["roster"] is JsonObject rosterObj
            && RosterFile.DeserializeFleetSnapshot(rosterObj) is RosterSnapshot remoteRoster)
        {
            _ = await _rosterFile.MergeFromPeerAsync(remoteRoster, cancellationToken);
        }

        if (payload["usageSnapshots"] is JsonArray usageArray)
        {
            foreach (JsonNode? item in usageArray)
            {
                if (PeerSyncJson.UsageSnapshotFromJson(item) is UsageSnapshot remoteUsage)
                {
                    UsageSnapshot merged = _quota.MergeSnapshot(remoteUsage);
                    _ = await _usageCache.MergeAsync(merged, cancellationToken);
                }
            }
        }

        if (payload["laneHistory"] is JsonArray historyArray && historyArray.Count > 0)
        {
            List<LaneHistoryEntry> incoming = [];
            foreach (JsonNode? item in historyArray)
            {
                if (LaneHistoryFile.ParseJson(item) is LaneHistoryEntry entry)
                {
                    incoming.Add(entry);
                }
            }

            if (incoming.Count > 0)
            {
                _ = await _rosterFile.History.MergeEntriesAsync(incoming, cancellationToken);
            }
        }

        if (payload["telemetry"] is JsonObject telemetryObj
            && PeerSyncJson.TelemetryFromJson(telemetryObj, peer.Machine, peer.Label, now, syncedAt: now) is PeerTelemetrySnapshot snapshot)
        {
            _ = await _telemetryCache.UpsertAsync(snapshot, cancellationToken);
            if (observedNotBefore is DateTimeOffset bound)
            {
                await ReconcileRemoteHoldersAsync(snapshot, bound, cancellationToken);
            }
        }
    }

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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Best-effort peer sync with {Machine} failed ({ExceptionType}): {Detail}")]
    private partial void LogBestEffortSyncFailed(string machine, string exceptionType, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Probe telemetry response from {Machine} could not be parsed as JSON: {Detail}")]
    private partial void LogProbeResponseParseFailed(string machine, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Error response body for HTTP {StatusCode} from peer could not be parsed as JSON: {Detail}")]
    private partial void LogErrorBodyParseFailed(int statusCode, string detail);
}
