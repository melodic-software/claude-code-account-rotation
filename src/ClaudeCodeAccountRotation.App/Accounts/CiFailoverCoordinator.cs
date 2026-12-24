using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Accounts;

internal sealed record SmartRotateRequest(
    IReadOnlyList<string>? RolePrefixes = null,
    bool? AvoidLiveHolders = null,
    bool AllowLiveOverlap = false,
    bool? RequeueFailedRuns = null,
    bool DryRun = false,
    AccountEmail? ExplicitTargetAccount = null,
    AccountEmail? ExpectedCurrentAccount = null,
    bool Force = false,
    AccountEmail? SourceAccount = null,
    bool AllowTokenWrites = true,
    bool AllowKeyWrites = true,
    IReadOnlyList<CiRole>? TargetRoles = null);

internal sealed record SmartRotateResult(
    bool DryRun,
    string? TargetAccount,
    IReadOnlyList<string> RotatedRoles,
    int RotatedCount,
    IReadOnlyList<string> SkippedRoles,
    int RequeuedRuns,
    int Failed,
    bool RateLimited,
    string Message,
    string? Refusal = null,
    IReadOnlyList<string>? ActiveHolders = null,
    IReadOnlyList<string>? RequeueErrors = null);

internal sealed partial class CiFailoverCoordinator(
    ClaudeCodeAccountRotationConfiguration configuration,
    FleetRuntimeConfig runtimeConfig,
    RosterFile rosterFile,
    QuotaState quota,
    LaneCatalogStore laneCatalog,
    ISecretStore secretStore,
    IGhApiReader reader,
    ICiSecretWriter secretWriter,
    AssignJobs assignJobs,
    KeyCreditMarks marks,
    FleetHolderReader holderReader,
    GhActionsRequeueService requeueService,
    AppEventBus eventBus,
    AppTelemetry telemetry,
    DiagnosticsRingBuffer diagnostics,
    TimeProvider clock,
    ILogger<CiFailoverCoordinator> logger) : IDisposable
{
    internal static readonly TimeSpan AutoRetryBackoff = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _rotationGate = new(1, 1);
    private readonly Lock _latchLock = new();
    private readonly Dictionary<string, (DateTimeOffset? ResetsAt, string Level)> _emittedLatches = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTimeOffset? ResetsAt, bool Succeeded, DateTimeOffset LastAttemptAt)> _rotationAttempts = new(StringComparer.OrdinalIgnoreCase);

    public CiAutomationOptions Policy => runtimeConfig.CiAutomation;

    public async Task<SmartRotateResult?> EvaluateAccountAsync(
        AccountEmail account,
        UsageSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        DateTimeOffset now = clock.GetUtcNow();
        Roster roster = await rosterFile.ReadAsync(cancellationToken);
        RosterEntry? entry = roster.Find(account);
        if (entry is null || !entry.CiRoles.Any())
        {
            return null;
        }

        CiAutomationOptions policy = Policy;
        UsageLimit? worstOpen = snapshot.Limits
            .Where(limit => limit.Kind is LimitKind.Session or LimitKind.WeeklyAll && !limit.HasResetBy(now))
            .OrderByDescending(static limit => limit.Percent)
            .FirstOrDefault();
        if (worstOpen is null || worstOpen.Percent < policy.RotateThresholdPercent)
        {
            return null;
        }

        bool exhausted = worstOpen.Percent >= 100.0;
        string eventType = exhausted ? AppEventTypes.CiExhausted : AppEventTypes.CiThresholdHit;
        if (TryLatchEvent(account.Value, worstOpen.ResetsAt, eventType))
        {
            IReadOnlyList<FleetHolder> activeHolders = await holderReader.ReadActiveHoldersAsync(cancellationToken);
            ConflictPolicy conflictPolicy = policy.AvoidLocalLiveHolders
                ? ConflictPolicy.AvoidLiveHolders
                : ConflictPolicy.AllowOverlap;
            AccountEmail? nextPick = await SelectNextCiAccountAsync(
                roster,
                activeHolders,
                excluded: new HashSet<AccountEmail> { account },
                requireKey: false,
                conflictPolicy,
                now,
                cancellationToken);

            List<string> backedRoles = [.. entry.CiRoles.Select(static assignment => assignment.Role.Prefix)];
            JsonObject eventPayload = new()
            {
                ["account"] = account.Value,
                ["percent"] = worstOpen.Percent,
                ["threshold"] = policy.RotateThresholdPercent,
                ["window"] = worstOpen.Label,
                ["roles"] = new JsonArray([.. backedRoles.Select(static r => (JsonNode)r)]),
                ["nextCiPick"] = nextPick?.Value,
                ["apiKeyAutoRotationEnabled"] = policy.ApiKeyAutoRotationEnabled,
                ["oauthCiAutoRotationEnabled"] = policy.OAuthCiAutoRotationEnabled,
            };
            _ = eventBus.Publish(eventType, eventPayload);
        }

        bool allowToken = policy.OAuthCiAutoRotationEnabled;
        bool allowKey = policy.ApiKeyAutoRotationEnabled;
        List<CiRole> autoEligibleRoles = [];
        foreach (CiRoleAssignment assignment in entry.CiRoles)
        {
            bool canRotateToken = allowToken && assignment.HasToken;
            bool canRotateKey = allowKey
                && laneCatalog.IsKeyedNow(assignment.Role)
                && assignment.Role.KeySecret is not null
                && assignment.HasKey;
            if (canRotateToken || canRotateKey)
            {
                autoEligibleRoles.Add(assignment.Role);
            }
        }

        if (autoEligibleRoles.Count == 0)
        {
            return null;
        }

        if (!TryBeginAutoRotation(account.Value, worstOpen.ResetsAt, now))
        {
            return null;
        }

        SmartRotateResult result;
        try
        {
            result = await SmartRotateAsync(
                new SmartRotateRequest(
                    AvoidLiveHolders: policy.AvoidLocalLiveHolders,
                    AllowLiveOverlap: !policy.AvoidLocalLiveHolders,
                    RequeueFailedRuns: policy.RequeueLimitFailedRuns,
                    DryRun: false,
                    Force: true,
                    SourceAccount: account,
                    AllowTokenWrites: allowToken,
                    AllowKeyWrites: allowKey,
                    TargetRoles: autoEligibleRoles),
                trigger: "auto_failover",
                cancellationToken: cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            RecordAutoRotationOutcome(account.Value, worstOpen.ResetsAt, succeeded: false, now);
            throw;
        }

        bool succeeded = result.RotatedCount > 0
            && result.Failed == 0
            && result.SkippedRoles.Count == 0
            && result.Refusal is null
            && !result.RateLimited;
        RecordAutoRotationOutcome(account.Value, worstOpen.ResetsAt, succeeded, now);
        return result;
    }

    public async Task<SmartRotateResult> SmartRotateAsync(
        SmartRotateRequest request,
        string trigger = "smart_rotate",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using System.Diagnostics.Activity? activity = telemetry.StartActivity("ci.smart_rotate");
        activity?.SetTag("ci.trigger", trigger);
        activity?.SetTag("ci.dry_run", request.DryRun);

        await _rotationGate.WaitAsync(cancellationToken);
        try
        {
            DateTimeOffset now = clock.GetUtcNow();
            CiAutomationOptions policy = Policy;
            Roster roster = await rosterFile.ReadAsync(cancellationToken);
            IReadOnlyList<FleetHolder> activeHolders = await holderReader.ReadActiveHoldersAsync(cancellationToken);
            bool avoidLive = !request.AllowLiveOverlap && (request.AvoidLiveHolders ?? policy.AvoidLocalLiveHolders);
            ConflictPolicy conflictPolicy = avoidLive ? ConflictPolicy.AvoidLiveHolders : ConflictPolicy.AllowOverlap;

            Result<WriteKeying, string> keying = await laneCatalog.KeyingForWriteAsync(cancellationToken);
            if (keying.IsFailure)
            {
                diagnostics.RecordRefusal(nameof(CiFailoverCoordinator), "CatalogUnreadable", keying.Error);
                return new SmartRotateResult(
                    request.DryRun,
                    null,
                    [],
                    0,
                    [],
                    0,
                    0,
                    false,
                    keying.Error,
                    Refusal: "CatalogUnreadable");
            }

            WriteKeying writeKeying = keying.Value;
            Func<CiRole, bool> catalogIsKeyed = writeKeying.IsKeyed;
            LaneCatalog? catalog = laneCatalog.Snapshot.Catalog;

            List<ResolvedRoleTarget> targets = ResolveTargetRoles(roster, request, policy, now);
            List<string> unlistedSkipped = [];
            if (catalog is not null)
            {
                List<ResolvedRoleTarget> listedTargets = [];
                foreach (ResolvedRoleTarget target in targets)
                {
                    if (laneCatalog.IsListed(target.Role, catalog))
                    {
                        listedTargets.Add(target);
                    }
                    else
                    {
                        unlistedSkipped.Add(target.Role.Prefix);
                    }
                }

                targets = listedTargets;
            }

            targets =
            [
                .. targets.Where(item =>
                    (request.AllowTokenWrites && item.Assignment.HasToken)
                    || (request.AllowKeyWrites && item.Assignment.HasKey && catalogIsKeyed(item.Role) && item.Role.KeySecret is not null)),
            ];
            if (targets.Count == 0)
            {
                if (unlistedSkipped.Count > 0)
                {
                    string unlistedMsg = "Skipped unlisted CI role(s) not in the lane catalog or extraTokenSecrets: " + string.Join(", ", unlistedSkipped) + ".";
                    diagnostics.RecordRefusal(nameof(CiFailoverCoordinator), "UnlistedCiRole", unlistedMsg);
                    return new SmartRotateResult(
                        request.DryRun,
                        null,
                        [],
                        0,
                        unlistedSkipped,
                        0,
                        0,
                        RateLimited: false,
                        unlistedMsg);
                }

                AccountEmail? suggested = await SelectNextCiAccountAsync(
                    roster,
                    activeHolders,
                    excluded: null,
                    requireKey: false,
                    conflictPolicy,
                    now,
                    cancellationToken);
                return new SmartRotateResult(
                    request.DryRun,
                    suggested?.Value,
                    [],
                    0,
                    [],
                    0,
                    0,
                    RateLimited: false,
                    "No CI roles need rotation right now.");
            }

            if (request.ExpectedCurrentAccount is AccountEmail expectedCurrent)
            {
                foreach (ResolvedRoleTarget target in targets)
                {
                    if (target.Holders.FirstOrDefault(holder => holder.Email != expectedCurrent) is RosterEntry mismatch)
                    {
                        string msg = $"Role {target.Role.Prefix} is currently held by {mismatch.Email.Value}, not expected {expectedCurrent.Value}.";
                        diagnostics.RecordRefusal(nameof(CiFailoverCoordinator), "CurrentAccountMismatch", msg);
                        return new SmartRotateResult(request.DryRun, null, [], 0, [], 0, 0, false, msg, Refusal: "CurrentAccountMismatch");
                    }
                }
            }

            bool isAutoFailover = string.Equals(trigger, "auto_failover", StringComparison.Ordinal);
            bool willWriteToken = request.AllowTokenWrites && targets.Any(static item => item.Assignment.HasToken);
            bool anyKeyedCandidate = request.AllowKeyWrites && targets.Any(item => item.Assignment.HasKey && catalogIsKeyed(item.Role) && item.Role.KeySecret is not null);
            List<string> rolePrefixes = [.. targets.Select(static item => item.Role.Prefix)];
            if (anyKeyedCandidate && writeKeying.KeyHalfRefusal is string keyHalfRefusal)
            {
                diagnostics.RecordRefusal(nameof(CiFailoverCoordinator), "CatalogUnreadable", keyHalfRefusal);
                return new SmartRotateResult(
                    request.DryRun,
                    null,
                    [],
                    0,
                    rolePrefixes,
                    0,
                    0,
                    false,
                    keyHalfRefusal,
                    Refusal: "CatalogUnreadable");
            }

            HashSet<string>? allowedAutoKeyOrgs = null;
            if (isAutoFailover && anyKeyedCandidate)
            {
                (HashSet<string> runningOrgs, bool gateRateLimited, string? gateError) =
                    await CheckAutoFailoverCostGatesAsync(targets, catalogIsKeyed, cancellationToken);
                if (gateRateLimited)
                {
                    string msg = gateError ?? GhApiReader.RateLimitMessage;
                    diagnostics.RecordRefusal(nameof(CiFailoverCoordinator), "CostGateUnreadable", msg);
                    return new SmartRotateResult(request.DryRun, null, [], 0, rolePrefixes, 0, 0, RateLimited: true, msg, Refusal: "CostGateUnreadable");
                }

                allowedAutoKeyOrgs = runningOrgs;
                if (allowedAutoKeyOrgs.Count == 0 && !willWriteToken)
                {
                    string msg = gateError ?? $"Skipped unattended API key rotation: {ConfigurationSwitchCatalog.Default.CostGate.Name} is not true (fail-closed).";
                    diagnostics.RecordRefusal(nameof(CiFailoverCoordinator), "CostGateDisabled", msg);
                    return new SmartRotateResult(request.DryRun, null, [], 0, rolePrefixes, 0, 0, false, msg, Refusal: "CostGateDisabled");
                }
            }

            Func<ResolvedRoleTarget, bool> effectiveKeyed = target =>
                request.AllowKeyWrites
                && target.Assignment.HasKey
                && catalogIsKeyed(target.Role)
                && target.Role.KeySecret is not null
                && (!isAutoFailover || (target.Role.Scope == CiSecretScope.Organization && allowedAutoKeyOrgs is not null && allowedAutoKeyOrgs.Contains(target.Role.Owner)));

            bool willWriteKey = targets.Any(effectiveKeyed);
            if (!willWriteToken && !willWriteKey)
            {
                return new SmartRotateResult(request.DryRun, null, [], 0, rolePrefixes, 0, 0, false, "No CI roles have permitted secret halves to rotate.");
            }

            HashSet<AccountEmail> currentHolders = [.. targets.SelectMany(static item => item.Holders).Select(static holder => holder.Email)];

            AccountEmail? chosen;
            if (request.ExplicitTargetAccount is AccountEmail explicitTarget)
            {
                if (conflictPolicy == ConflictPolicy.AvoidLiveHolders
                    && BurnOrderPlanner.IsHeldByOnlineHolder(explicitTarget, activeHolders))
                {
                    IReadOnlyList<string> heldOn = FleetHolderReader.DescribeHoldersFor(explicitTarget, activeHolders);
                    string msg = $"{explicitTarget.Value} is held live on {string.Join(", ", heldOn)}. Switch that side off it first, or pass allowLiveOverlap=true.";
                    diagnostics.RecordRefusal(nameof(CiFailoverCoordinator), "LiveHolderConflict", msg);
                    return new SmartRotateResult(
                        request.DryRun,
                        explicitTarget.Value,
                        [],
                        0,
                        [],
                        0,
                        0,
                        false,
                        msg,
                        Refusal: "LiveHolderConflict",
                        ActiveHolders: heldOn);
                }

                chosen = explicitTarget;
            }
            else
            {
                chosen = await SelectNextCiAccountAsync(
                    roster,
                    activeHolders,
                    excluded: currentHolders,
                    requireKey: willWriteKey,
                    conflictPolicy,
                    now,
                    cancellationToken,
                    requireToken: willWriteToken);
            }

            if (chosen is not AccountEmail targetAccount)
            {
                string msg = "No eligible non-local burn-order account with stored CI credentials is available for rotation.";
                diagnostics.RecordRefusal(nameof(CiFailoverCoordinator), "NoEligibleCiAccount", msg);
                return new SmartRotateResult(request.DryRun, null, [], 0, rolePrefixes, 0, 0, false, msg, Refusal: "NoEligibleCiAccount");
            }

            RosterEntry? targetEntry = roster.Find(targetAccount);
            if (targetEntry is null)
            {
                return new SmartRotateResult(request.DryRun, targetAccount.Value, [], 0, [], 0, 0, false, targetAccount.Value + " is not on the roster.", Refusal: "NotOnRoster");
            }

            string? tokenValue = null;
            if (willWriteToken)
            {
                Result<string?, string> tokenRead = await secretStore.ReadRecordedAsync(targetEntry, SecretKind.CiToken, cancellationToken);
                if (tokenRead.IsFailure || string.IsNullOrWhiteSpace(tokenRead.Value))
                {
                    string msg = tokenRead.IsFailure ? tokenRead.Error : $"No CI token is stored for {targetAccount.Value}.";
                    diagnostics.RecordRefusal(nameof(CiFailoverCoordinator), "NoStoredToken", msg);
                    return new SmartRotateResult(request.DryRun, targetAccount.Value, [], 0, [], 0, 0, false, msg, Refusal: "NoStoredToken");
                }

                tokenValue = tokenRead.Value;
            }

            string? keyValue = null;
            if (willWriteKey)
            {
                Result<string?, string> keyRead = await secretStore.ReadRecordedAsync(targetEntry, SecretKind.ConsoleApiKey, cancellationToken);
                if (keyRead.IsFailure || string.IsNullOrWhiteSpace(keyRead.Value))
                {
                    string msg = keyRead.IsFailure ? keyRead.Error : $"No Console API key is stored for {targetAccount.Value}.";
                    diagnostics.RecordRefusal(nameof(CiFailoverCoordinator), "NoConsoleKey", msg);
                    return new SmartRotateResult(request.DryRun, targetAccount.Value, [], 0, [], 0, 0, false, msg, Refusal: "NoConsoleKey");
                }

                ExtraUsageState? extraUsage = quota.MergedFor(targetAccount)?.Merged.ExtraUsage;
                CostSettingsAnswer recordedAnswer = targetEntry.CostSettingsConfirmedOn is not null
                    ? new CostSettingsAnswer(CostSetting.Off, CostSetting.Off)
                    : CostSettingsAnswer.None;
                if (CostGate.Check(targetAccount, recordedAnswer, extraUsage) is CostGateRefusal costRefusal)
                {
                    diagnostics.RecordRefusal(nameof(CiFailoverCoordinator), costRefusal.Code, costRefusal.Message);
                    return new SmartRotateResult(request.DryRun, targetAccount.Value, [], 0, rolePrefixes, 0, 0, false, costRefusal.Message, Refusal: costRefusal.Code);
                }

                if (extraUsage is null)
                {
                    string msg = $"Extra usage is unverified for {targetAccount.Value} (no usage read yet). Refresh usage and confirm extra usage is off before its key is sent.";
                    diagnostics.RecordRefusal(nameof(CiFailoverCoordinator), CostGate.Unconfirmed, msg);
                    return new SmartRotateResult(request.DryRun, targetAccount.Value, [], 0, rolePrefixes, 0, 0, false, msg, Refusal: CostGate.Unconfirmed);
                }

                if (ApiCreditPool.IsExhausted(targetEntry, now))
                {
                    string msg = $"API credit is exhausted for {targetAccount.Value}, so its key was not sent.";
                    diagnostics.RecordRefusal(nameof(CiFailoverCoordinator), "ApiCreditExhausted", msg);
                    return new SmartRotateResult(request.DryRun, targetAccount.Value, [], 0, rolePrefixes, 0, 0, false, msg, Refusal: "ApiCreditExhausted");
                }

                keyValue = keyRead.Value;
            }

            if (request.DryRun)
            {
                return new SmartRotateResult(
                    DryRun: true,
                    targetAccount.Value,
                    rolePrefixes,
                    rolePrefixes.Count,
                    unlistedSkipped,
                    0,
                    0,
                    RateLimited: false,
                    $"Dry run: would rotate {rolePrefixes.Count} role(s) to {targetAccount.Value}.");
            }

            List<CiRole> targetRoles = [.. targets.Select(static item => item.Role)];
            Result<RotationWriteOutcome, AssignRefusal> held = await assignJobs.HoldingAllAsync(
                targetRoles,
                () => ExecuteWritesAsync(targets, targetEntry, tokenValue, keyValue, effectiveKeyed, trigger, recheckCostGateBeforeKeySend: isAutoFailover, cancellationToken));

            if (held.IsFailure)
            {
                diagnostics.RecordRefusal(nameof(CiFailoverCoordinator), held.Error.Code, held.Error.Message);
                return new SmartRotateResult(request.DryRun, targetAccount.Value, [], 0, rolePrefixes, 0, 0, false, held.Error.Message, Refusal: held.Error.Code);
            }

            RotationWriteOutcome outcome = held.Value;
            int requeuedRuns = 0;
            IReadOnlyList<string>? requeueErrors = null;
            bool shouldRequeue = request.RequeueFailedRuns ?? policy.RequeueLimitFailedRuns;
            if (shouldRequeue && outcome.RotatedRoles.Count > 0 && !outcome.RateLimited)
            {
                RequeueSummary requeue = await requeueService.RequeueLimitFailedRunsAsync(
                    configuration.LaneRepositories,
                    GhActionsRequeueService.DefaultFailureWindow,
                    cancellationToken);
                requeuedRuns = requeue.RequeuedRuns.Count;
                requeueErrors = requeue.Errors.Count > 0 ? requeue.Errors : null;
            }

            if (outcome.RotatedRoles.Count > 0)
            {
                _ = eventBus.Publish(AppEventTypes.CiRotated, new JsonObject
                {
                    ["trigger"] = trigger,
                    ["targetAccount"] = targetAccount.Value,
                    ["rotatedRoles"] = new JsonArray([.. outcome.RotatedRoles.Select(static r => (JsonNode)r)]),
                    ["requeuedRuns"] = requeuedRuns,
                });
            }

            List<string> allSkipped = [.. unlistedSkipped, .. outcome.SkippedRoles];
            string requeueSuffix = requeuedRuns > 0 ? $" and requeued {requeuedRuns} failed run(s)." : ".";
            string summaryMessage = outcome.RotatedRoles.Count > 0
                ? $"Rotated {outcome.RotatedRoles.Count} role(s) to {targetAccount.Value}" + requeueSuffix
                : "No CI roles were rotated.";
            return new SmartRotateResult(
                DryRun: false,
                targetAccount.Value,
                outcome.RotatedRoles,
                outcome.RotatedRoles.Count,
                allSkipped,
                requeuedRuns,
                outcome.Failed,
                outcome.RateLimited,
                summaryMessage,
                RequeueErrors: requeueErrors);
        }
        finally
        {
            _rotationGate.Release();
        }
    }

    public void Dispose() => _rotationGate.Dispose();

    private bool TryLatchEvent(string account, DateTimeOffset? resetsAt, string level)
    {
        lock (_latchLock)
        {
            if (_emittedLatches.TryGetValue(account, out (DateTimeOffset? ResetsAt, string Level) existing)
                && existing.ResetsAt == resetsAt
                && (string.Equals(existing.Level, level, StringComparison.Ordinal)
                    || string.Equals(existing.Level, AppEventTypes.CiExhausted, StringComparison.Ordinal)))
            {
                return false;
            }

            _emittedLatches[account] = (resetsAt, level);
            return true;
        }
    }

    private bool TryBeginAutoRotation(string account, DateTimeOffset? resetsAt, DateTimeOffset now)
    {
        lock (_latchLock)
        {
            if (_rotationAttempts.TryGetValue(account, out (DateTimeOffset? ResetsAt, bool Succeeded, DateTimeOffset LastAttemptAt) existing)
                && existing.ResetsAt == resetsAt
                && (existing.Succeeded || now - existing.LastAttemptAt < AutoRetryBackoff))
            {
                return false;
            }

            _rotationAttempts[account] = (resetsAt, Succeeded: false, now);
            return true;
        }
    }

    private void RecordAutoRotationOutcome(string account, DateTimeOffset? resetsAt, bool succeeded, DateTimeOffset now)
    {
        lock (_latchLock)
        {
            _rotationAttempts[account] = (resetsAt, succeeded, now);
        }
    }
}
