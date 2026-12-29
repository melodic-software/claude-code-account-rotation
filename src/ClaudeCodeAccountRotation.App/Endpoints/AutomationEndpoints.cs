using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Routing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Net.Http.Headers;
using static ClaudeCodeAccountRotation.App.Endpoints.EndpointRefusals;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static class AutomationEndpoints
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder mutations = routes.MapGroup("/api").AddEndpointFilter<SameOriginMutationFilter>();

        routes.MapGet("/api/status", HandleStatusAsync);
        routes.MapGet("/api/recommendations", HandleRecommendationsAsync);
        routes.MapGet("/api/diagnostics", HandleDiagnosticsAsync);
        routes.MapGet("/api/events", AutomationEventEndpoints.HandleEventsSseAsync);
        mutations.MapPost("/machines/{machine}/refresh", AutomationEventEndpoints.HandleMachineRefreshAsync);

        AutomationSettingsEndpoints.Map(routes, mutations);
        ObservabilityEndpoints.Map(routes.MapGroup("/api"));
    }

    internal sealed record EventStreamServices(AppEventBus EventBus, TimeProvider Clock, IHostApplicationLifetime Lifetime);

    internal static Task HandleEventsSseAsync(
        HttpContext http,
        int? replay,
        EventStreamServices services,
        CancellationToken cancellationToken) =>
        AutomationEventEndpoints.HandleEventsSseAsync(http, replay, services, cancellationToken);

    internal static bool TryParseLastEventId(string? raw, out string? epoch, out long sequence) =>
        AutomationEventEndpoints.TryParseLastEventId(raw, out epoch, out sequence);

    internal sealed record StatusServices(
        DashboardAssembler Assembler,
        FleetRuntimeConfig RuntimeConfig,
        QuotaState Quota,
        RosterFile RosterFile,
        CiLaneAttributionStore Attribution,
        DiagnosticsRingBuffer Diagnostics,
        CiFailoverRunner Failover,
        FleetHolderReader HolderReader,
        TimeProvider Clock,
        RemotePeerRegistry RemotePeers,
        IPeerTransport PeerTransport);

    internal sealed record DiagnosticsServices(
        DiagnosticsRingBuffer Diagnostics,
        HealthCheckService HealthChecks,
        RollingJsonLogProvider? LogProvider,
        FleetRuntimeConfig RuntimeConfig,
        RemotePeerRegistry RemotePeers,
        IPeerTransport PeerTransport,
        TimeProvider Clock,
        AppEventBus EventBus);

    private static async Task<IResult> HandleStatusAsync(
        HttpContext http,
        string? machine,
        [AsParameters] StatusServices services,
        CancellationToken cancellationToken)
    {
        if (RemoteReadRefusal(machine, services.RuntimeConfig, services.RemotePeers, out RemotePeerConfiguration? peer) is IResult refusal)
        {
            return refusal;
        }

        if (peer is not null)
        {
            (string? safeJson, IResult? proxyError) = await FetchValidatedPeerJsonAsync(
                services.PeerTransport,
                RequestTo(peer, "GET /api/peer/status", ReadOnlyMemory<byte>.Empty, services.Clock.GetUtcNow()),
                "StatusUnsupported",
                cancellationToken);
            if (proxyError is not null)
            {
                return proxyError;
            }

            return ConditionalJson(http, ComputeStableStatusEtag(safeJson!), safeJson!);
        }

        (string etag, string json) = await BuildLocalStatusAsync(services, sanitizeForPeer: false, cancellationToken);
        return ConditionalJson(http, etag, json);
    }

    private static IResult ConditionalJson(HttpContext http, string etag, string json)
    {
        http.Response.Headers.ETag = etag;
        http.Response.Headers.CacheControl = "no-store";
        if (MatchesIfNoneMatch(http.Request, etag))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        return Results.Content(json, "application/json; charset=utf-8", Encoding.UTF8);
    }

    internal static async Task<(string Etag, string Json)> BuildLocalStatusAsync(
        StatusServices services,
        bool sanitizeForPeer,
        CancellationToken cancellationToken)
    {
        DashboardView dash = await services.Assembler.AssembleAsync(cancellationToken);
        DateTimeOffset now = services.Clock.GetUtcNow();
        CiAutomationOptions policy = services.RuntimeConfig.CiAutomation;
        Roster roster = await services.RosterFile.ReadAsync(cancellationToken);
        IReadOnlyList<FleetHolder> holders = await services.HolderReader.ReadActiveHoldersAsync(cancellationToken);

        LocalMachine local = new(dash.MachineId ?? "local", dash.MachineLabel ?? "This machine", dash.LocalSide ?? "local");

        List<object> activeSides = ActiveSides(dash, holders, local);

        List<object> peers =
        [
            .. (dash.RemotePeers ?? []).Select(peer => (object)new
            {
                machineId = peer.MachineId,
                label = peer.Label,
                online = peer.Online,
                paused = peer.Paused,
                lastSyncedAt = peer.LastSyncedAt,
                syncLagSeconds = peer.LastSyncedAt is DateTimeOffset synced ? (int)Math.Max(0, Math.Round((now - synced).TotalSeconds)) : (int?)null,
                lastSeenAt = peer.LastSeenAt,
                versionDrift = peer.VersionDrift,
            }),
        ];

        AccountFindings accounts = FindAccountIssues(dash, services.Quota, now, policy);

        ConflictPolicy conflictPolicy = CiSpareRules.From(policy).Conflict;
        AccountEmail? nextCiPick = await services.Failover.SelectNextCiAccountAsync(
            new CiAccountSearch(roster, now) { ActiveHolders = holders, ConflictPolicy = conflictPolicy },
            cancellationToken);

        IReadOnlyList<CiLaneAttributionSummary> laneAttribution = services.Attribution.GetSummary(TimeSpan.FromDays(7), now);
        IReadOnlyList<DiagnosticEntry> recentDiagErrors = [.. services.Diagnostics.Snapshot(20).Where(static e => e.Level is "error" or "warning").Take(10)];

        List<string> notices = [.. dash.Warnings.Take(10)];
        var alerts = dash.Alerts.Select(static a => new
        {
            account = a.Account,
            level = a.Level,
            percent = a.Percent,
            threshold = a.Threshold,
            window = a.Window,
            bestSpare = a.BestSpare,
        }).ToList();
        List<object> recentErrors = sanitizeForPeer
            ? [.. recentDiagErrors.Select(static e => (object)new
            {
                timestamp = e.Timestamp,
                level = e.Level,
                category = e.Category,
                refusal = e.Refusal,
            })]
            : [.. recentDiagErrors.Select(static e => (object)new
            {
                timestamp = e.Timestamp,
                level = e.Level,
                category = e.Category,
                refusal = e.Refusal,
                message = e.Message,
            })];
        var errors = new
        {
            refresh = accounts.RefreshErrors,
            diagnosticsCount = services.Diagnostics.TotalRecorded,
            recent = recentErrors,
        };
        var refresh = new
        {
            inProgress = dash.Refresh.InProgress,
            lockedUntil = dash.Refresh.LockedUntil,
        };

        object payload = new
        {
            machineId = local.Id,
            machineLabel = local.Label,
            localSide = local.Side,
            version = dash.Version ?? AppVersion.Current,
            activeSides,
            peers,
            notices,
            alerts,
            burnNow = accounts.BurnNow,
            stale = accounts.Stale,
            errors,
            nextCiPick = nextCiPick?.Value,
            laneAttribution,
            refresh,
        };

        string json = JsonSerializer.Serialize(payload, JsonSerializerOptions.Web);
        return (ComputeStableStatusEtag(json), json);
    }

    private static List<object> ActiveSides(DashboardView dash, IReadOnlyList<FleetHolder> holders, LocalMachine local)
    {
        List<object> activeSides = [];
        if (dash.LiveAccount?.Email is string localLive)
        {
            activeSides.Add(new
            {
                machineId = local.Id,
                machineLabel = local.Label,
                side = local.Side,
                online = true,
                account = localLive,
            });
        }

        foreach (FleetHolder localHolder in holders.Where(h =>
            h.IsLocal && !string.Equals(h.Side, local.Side, StringComparison.OrdinalIgnoreCase)))
        {
            activeSides.Add(new
            {
                machineId = local.Id,
                machineLabel = local.Label,
                side = localHolder.Side,
                online = localHolder.Online,
                account = localHolder.Account.Value,
            });
        }

        foreach (RemotePeerDashboardView peer in dash.RemotePeers ?? [])
        {
            foreach (RemotePeerSideView side in peer.Sides.Where(static s => s.LiveAccount is not null))
            {
                activeSides.Add(new
                {
                    machineId = peer.MachineId,
                    machineLabel = peer.Label,
                    side = side.Side,
                    online = peer.Online && side.Online,
                    account = side.LiveAccount,
                });
            }
        }

        return activeSides;
    }

    private static AccountFindings FindAccountIssues(DashboardView dash, QuotaState quota, DateTimeOffset now, CiAutomationOptions policy)
    {
        BurnPolicy? burnPolicy = CiSpareRules.From(policy).Burn;
        List<object> burnNow = [];
        List<object> stale = [];
        List<object> refreshErrors = [];
        double staleSecondsThreshold = policy.StaleThresholdMinutes * 60.0;

        foreach (AccountCardView card in dash.Accounts)
        {
            AccountEmail? parsed = AccountEmail.Parse(card.Email).Match(static ok => (AccountEmail?)ok, static _ => null);
            if (parsed is null)
            {
                continue;
            }

            IReadOnlyList<UsageLimit> limits = quota.MergedLimitsFor(parsed.Value);
            RefreshFailureReason refreshFailure = quota.DisqualifyingFailureFor(parsed.Value);
            bool subscriptionActive = card.Roster is null
                || SubscriptionStatuses.ParseOrDefault(card.Roster.SubscriptionStatus) == SubscriptionStatus.Active;
            if (card.Roster is not { Paused: true }
                && subscriptionActive
                && !RefreshFailureReasons.DisqualifiesRotation(refreshFailure)
                && BurnOrderPlanner.IsBurnNow(limits, now, burnPolicy))
            {
                burnNow.Add(BurnNowView(card.Email, limits, now));
            }

            if (quota.LatestFor(parsed.Value) is UsageSnapshot latest)
            {
                double ageSeconds = Math.Max(0.0, (now - latest.CapturedAt).TotalSeconds);
                if (ageSeconds >= staleSecondsThreshold)
                {
                    stale.Add(new
                    {
                        email = card.Email,
                        capturedAt = latest.CapturedAt,
                        stalenessSeconds = (int)Math.Round(ageSeconds),
                        failureReason = card.Refresh.FailureReason,
                    });
                }
            }

            if (!string.IsNullOrWhiteSpace(card.Refresh.FailureReason))
            {
                refreshErrors.Add(new
                {
                    email = card.Email,
                    reason = card.Refresh.FailureReason,
                    message = card.Refresh.Message,
                    recoveryHint = card.Refresh.RecoveryHint,
                });
            }
        }

        return new AccountFindings(burnNow, stale, refreshErrors);
    }

    private static object BurnNowView(string email, IReadOnlyList<UsageLimit> limits, DateTimeOffset now)
    {
        UsageLimit? weekly = OpenUsageLimits.Weekly(limits, now);
        return new
        {
            email,
            weeklyPercent = weekly?.Percent,
            headroomPercent = weekly is null ? (double?)null : Math.Max(0.0, 100.0 - weekly.Percent),
            weeklyResetsAt = weekly?.ResetsAt,
        };
    }

    private sealed record LocalMachine(string Id, string Label, string Side);

    private sealed record AccountFindings(
        IReadOnlyList<object> BurnNow,
        IReadOnlyList<object> Stale,
        IReadOnlyList<object> RefreshErrors);

    internal sealed record RecommendationServices(
        FleetRuntimeConfig RuntimeConfig,
        RosterFile RosterFile,
        QuotaState Quota,
        FleetHolderReader HolderReader,
        CiFailoverRunner Failover,
        TimeProvider Clock);

    private static async Task<IResult> HandleRecommendationsAsync(
        [AsParameters] RecommendationServices services,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = services.Clock.GetUtcNow();
        CiAutomationOptions policy = services.RuntimeConfig.CiAutomation;
        var spareRules = CiSpareRules.From(policy);
        Roster roster = await services.RosterFile.ReadAsync(cancellationToken);
        IReadOnlyList<FleetHolder> holders = await services.HolderReader.ReadActiveHoldersAsync(cancellationToken);

        List<BurnCandidate> candidates = [];
        int order = 0;
        foreach (RosterEntry entry in roster.Entries)
        {
            RefreshFailureReason refreshFailure = services.Quota.DisqualifyingFailureFor(entry.Email);
            DateTimeOffset? capturedAt = services.Quota.MergedFor(entry.Email)?.Card.CapturedAt;
            candidates.Add(BurnCandidate.From(entry, services.Quota.MergedLimitsFor(entry.Email), now, rosterOrder: order++) with
            {
                RefreshFailure = refreshFailure,
                UsageCapturedAt = capturedAt,
            });
        }

        IReadOnlyList<BurnRankedAccount> ranked = BurnOrderPlanner.RankBurnOrder(candidates, holders, now, spareRules.Burn);
        LocalAutomationOptions local = services.RuntimeConfig.LocalAutomation;
        AccountEmail? localPick = ProactiveRotationPolicy.SelectLocalTarget(new LocalSelectionRequest(
            candidates,
            holders,
            now,
            local.FiveHourThresholdPercent,
            local.SevenDayThresholdPercent,
            Excluded: roster.Entries.Where(static entry => entry.HasTokenHalf).Select(static entry => entry.Email).ToHashSet(),
            BurnPolicy: spareRules.Burn,
            AdmitFiveHourMaxPercent: local.EffectiveAdmitFiveHourMaxPercent,
            AdmitSevenDayMaxPercent: local.EffectiveAdmitSevenDayMaxPercent,
            StaleThreshold: TimeSpan.FromMinutes(policy.StaleThresholdMinutes))).TargetAccount;
        HashSet<AccountEmail> excludeLocal = localPick is AccountEmail selected ? [selected] : [];

        CiAccountSearch search = new(roster, now) { ActiveHolders = holders, ConflictPolicy = spareRules.Conflict };
        AccountEmail? nextCiPick = await services.Failover.SelectNextCiAccountAsync(search with { Excluded = excludeLocal }, cancellationToken)
            ?? (localPick is null ? null : await services.Failover.SelectNextCiAccountAsync(search, cancellationToken))
            ?? BurnOrderPlanner.SelectNextCiAccount([.. candidates.Where(candidate => !excludeLocal.Contains(candidate.Email))], holders, now, spareRules)
            ?? BurnOrderPlanner.SelectNextCiAccount(candidates, holders, now, spareRules);

        return Results.Ok(new
        {
            computedAt = now,
            nextLocalPick = localPick?.Value,
            nextCiPick = nextCiPick?.Value,
            burnNow = ranked.Where(static r => r.IsBurnNow).Select(static r => r.Candidate.Email.Value).ToList(),
            policy = new
            {
                burnNowWindowHours = policy.BurnNowWindowHours,
                rotateThresholdPercent = policy.RotateThresholdPercent,
                fiveHourThresholdPercent = policy.EffectiveFiveHourThresholdPercent,
                sevenDayThresholdPercent = policy.EffectiveSevenDayThresholdPercent,
                avoidLocalLiveHolders = policy.AvoidLocalLiveHolders,
            },
            ranked = ranked.Select(static item => new
            {
                email = item.Candidate.Email.Value,
                standing = item.Standing.ToString().ToLowerInvariant(),
                weeklyResetsAt = item.WeeklyResetsAt,
                nextResetAt = item.NextResetAt,
                headroomPercent = item.HeadroomPercent,
                worstUsedPercent = item.WorstUsedPercent,
                isBurnNow = item.IsBurnNow,
                isHeldLiveOnOnlineSide = item.IsHeldLiveOnOnlineSide,
            }).ToList(),
        });
    }

    private static async Task<IResult> HandleDiagnosticsAsync(
        int? limit,
        string? machine,
        [AsParameters] DiagnosticsServices services,
        CancellationToken cancellationToken)
    {
        if (RemoteReadRefusal(machine, services.RuntimeConfig, services.RemotePeers, out RemotePeerConfiguration? peer) is IResult refusal)
        {
            return refusal;
        }

        if (peer is not null)
        {
            string operation = limit is int requested && requested > 0
                ? "GET /api/peer/diagnostics?limit=" + requested.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : "GET /api/peer/diagnostics";
            (string? safeJson, IResult? proxyError) = await FetchValidatedPeerJsonAsync(
                services.PeerTransport,
                RequestTo(peer, operation, ReadOnlyMemory<byte>.Empty, services.Clock.GetUtcNow()),
                "DiagnosticsUnsupported",
                cancellationToken);
            return proxyError ?? Results.Content(safeJson!, "application/json; charset=utf-8", Encoding.UTF8);
        }

        object payload = await BuildLocalDiagnosticsAsync(limit, services, sanitizeForPeer: false, cancellationToken);
        return Results.Ok(payload);
    }

    internal static async Task<object> BuildLocalDiagnosticsAsync(
        int? limit,
        DiagnosticsServices services,
        bool sanitizeForPeer,
        CancellationToken cancellationToken)
    {
        DiagnosticsRingBuffer diagnostics = services.Diagnostics;
        HealthReport health = await services.HealthChecks.CheckHealthAsync(cancellationToken);
        int boundedLimit = limit is int requested && requested > 0 ? Math.Min(requested, diagnostics.Capacity) : diagnostics.Capacity;
        IReadOnlyList<DiagnosticEntry> entries = diagnostics.Snapshot(boundedLimit);
        LogRetentionStats? logs = services.LogProvider?.GetRetentionStats();
        (Uri? webhookEndpoint, string? webhookSource) = services.EventBus.ResolvedWebhookEndpoint is null
            ? (null, null)
            : AppEventBus.ResolveWebhookWithSource(
                services.RuntimeConfig.CiAutomation,
                Environment.GetEnvironmentVariable);

        object? logsPayload = logs;
        if (logs is not null && sanitizeForPeer)
        {
            logsPayload = new
            {
                fileCount = logs.FileCount,
                totalBytes = logs.TotalBytes,
                maxFileBytes = logs.MaxFileBytes,
                maxFiles = logs.MaxFiles,
                maxTotalBytes = logs.MaxTotalBytes,
                otlpConfigured = !string.IsNullOrWhiteSpace(logs.OtlpEndpoint),
            };
        }

        object entriesPayload = sanitizeForPeer
            ? entries.Select(static e => new
            {
                timestamp = e.Timestamp,
                level = e.Level,
                category = e.Category,
                refusal = e.Refusal,
                statusCode = e.StatusCode,
            }).ToList()
            : entries;

        return new
        {
            machineId = services.RuntimeConfig.Machine.Id.Value,
            health = new
            {
                status = health.Status.ToString(),
                totalDurationMs = Math.Round(health.TotalDuration.TotalMilliseconds, 2),
                checks = health.Entries.ToDictionary(
                    static pair => pair.Key,
                    static pair => new { status = pair.Value.Status.ToString(), description = pair.Value.Description }),
            },
            capacity = diagnostics.Capacity,
            totalRecorded = diagnostics.TotalRecorded,
            logs = logsPayload,
            webhookConfigured = webhookEndpoint is not null,
            webhookSource,
            entries = entriesPayload,
        };
    }

    private static IResult? RemoteReadRefusal(
        string? machine,
        FleetRuntimeConfig runtimeConfig,
        RemotePeerRegistry remotePeers,
        out RemotePeerConfiguration? peer)
    {
        peer = null;
        if (string.IsNullOrWhiteSpace(machine))
        {
            return null;
        }

        return MachineRefusal(machine, runtimeConfig, remotePeers, out peer);
    }

    internal static IResult? MachineRefusal(
        string machine,
        FleetRuntimeConfig runtimeConfig,
        RemotePeerRegistry remotePeers,
        out RemotePeerConfiguration? peer)
    {
        peer = null;
        string normalized = machine.Trim();
        if (string.Equals(normalized, "local", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, runtimeConfig.Machine.Id.Value, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        peer = remotePeers.All.FirstOrDefault(p =>
            string.Equals(p.Machine.Value, normalized, StringComparison.OrdinalIgnoreCase));
        if (peer is null)
        {
            return Results.NotFound(new { error = "unknown machine '" + normalized + "'" });
        }

        return peer.Paused
            ? Results.Json(
                new { error = "sync is paused for peer " + peer.Machine.Value, paused = true },
                statusCode: StatusCodes.Status409Conflict)
            : null;
    }

    internal static PeerTransportRequest RequestTo(
        RemotePeerConfiguration peer,
        string operation,
        ReadOnlyMemory<byte> payload,
        DateTimeOffset sentAt) =>
        new(new TargetId(peer.Machine, PeerV2ImportHandler.LocalSideName), operation, payload, sentAt);

    private static async Task<(string? SafeJson, IResult? ErrorResult)> FetchValidatedPeerJsonAsync(
        IPeerTransport peerTransport,
        PeerTransportRequest request,
        string unsupportedRefusal,
        CancellationToken cancellationToken)
    {
        Result<PeerTransportResponse, string> response = await peerTransport.SendAsync(request, cancellationToken);
        if (response.IsFailure)
        {
            return (null, Refused("PeerUnreachable", PeerPayloadSanitizer.SanitizeErrorMessage(response.Error) ?? "peer unreachable"));
        }

        int statusCode = response.Value.StatusCode;
        string text = Encoding.UTF8.GetString(response.Value.Payload.Span);
        if (statusCode == StatusCodes.Status404NotFound)
        {
            return (null, Refused(unsupportedRefusal, "Update the remote peer to support this read endpoint."));
        }

        if (statusCode is < 200 or >= 300)
        {
            return (null, BuildSanitizedPeerErrorResult(statusCode, text));
        }

        if (!TryValidatePeerJson(text, out _))
        {
            return (null, PeerPayloadRejected());
        }

        return (text, null);
    }

    internal static IResult PeerPayloadRejected() =>
        Results.Json(
            new { error = "peer payload failed sanitization check" },
            statusCode: StatusCodes.Status502BadGateway);

    private static IResult BuildSanitizedPeerErrorResult(int statusCode, string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return Results.Json(new { error = "peer returned HTTP " + statusCode }, statusCode: statusCode);
        }

        if (!TryValidatePeerJson(rawBody, out JsonObject? parsed) || parsed is null)
        {
            return Results.Json(
                new { error = "peer error payload failed sanitization check" },
                statusCode: StatusCodes.Status502BadGateway);
        }

        JsonObject sanitized = [];
        if (JsonText.ReadString(parsed, "error") is string err)
        {
            sanitized["error"] = PeerPayloadSanitizer.SanitizeErrorMessage(err) ?? "peer error";
        }

        if (JsonText.ReadString(parsed, "refusal") is string refusal)
        {
            sanitized["refusal"] = refusal;
        }

        if (JsonText.ReadString(parsed, "message") is string message)
        {
            sanitized["message"] = PeerPayloadSanitizer.SanitizeErrorMessage(message) ?? "peer error";
        }

        if (JsonText.Bool(parsed, "paused") is bool paused)
        {
            sanitized["paused"] = paused;
        }

        if (JsonText.Bool(parsed, "syncPaused") is bool syncPaused)
        {
            sanitized["syncPaused"] = syncPaused;
        }

        if (sanitized.Count == 0)
        {
            sanitized["error"] = "peer returned HTTP " + statusCode;
        }

        return Results.Json(sanitized, statusCode: statusCode);
    }

    private static string ComputeStableStatusEtag(string json)
    {
        if (JsonNode.Parse(json) is not JsonObject parsed)
        {
            return ComputeStrongEtag(json);
        }

        if (parsed["peers"] is JsonArray peersArray)
        {
            foreach (JsonObject peerObj in peersArray.OfType<JsonObject>())
            {
                peerObj.Remove("syncLagSeconds");
            }
        }

        if (parsed["stale"] is JsonArray staleArray)
        {
            foreach (JsonObject staleObj in staleArray.OfType<JsonObject>())
            {
                staleObj.Remove("stalenessSeconds");
            }
        }

        return ComputeStrongEtag(parsed.ToJsonString());
    }

    internal static bool TryValidatePeerJson(string text, out JsonObject? parsedObj)
    {
        parsedObj = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        try
        {
            var parsed = JsonNode.Parse(text);
            if (parsed is not JsonObject obj || PeerPayloadSanitizer.ContainsForbiddenSecretKey(obj))
            {
                return false;
            }

            parsedObj = obj;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string ComputeStrongEtag(string json)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return "\"" + Convert.ToHexStringLower(hash)[..32] + "\"";
    }

    private static bool MatchesIfNoneMatch(HttpRequest request, string etag)
    {
        if (!request.Headers.TryGetValue(HeaderNames.IfNoneMatch, out Microsoft.Extensions.Primitives.StringValues values) || values.Count == 0)
        {
            return false;
        }

        return values
            .Where(static raw => !string.IsNullOrWhiteSpace(raw))
            .SelectMany(static raw => raw!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Any(token => token == "*" || string.Equals(token, etag, StringComparison.Ordinal));
    }
}
