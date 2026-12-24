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

internal sealed record CiAccountSearch(Roster Roster, DateTimeOffset Now)
{
    public IReadOnlyList<FleetHolder> ActiveHolders { get; init; } = [];

    public IReadOnlySet<AccountEmail>? Excluded { get; init; }

    public ConflictPolicy ConflictPolicy { get; init; } = ConflictPolicy.AvoidLiveHolders;

    public bool RequireKey { get; init; }

    public bool RequireToken { get; init; } = true;
}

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
    private const string AutoFailoverTrigger = "auto_failover";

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
            await PublishLimitEventAsync(eventType, entry, worstOpen, policy, new CiAccountSearch(roster, now), cancellationToken);
        }

        bool allowToken = policy.OAuthCiAutoRotationEnabled;
        bool allowKey = policy.ApiKeyAutoRotationEnabled;
        List<CiRole> autoEligibleRoles =
        [
            .. entry.CiRoles
                .Where(assignment => (allowToken && assignment.HasToken) || (allowKey && IsRotatableKey(assignment)))
                .Select(static assignment => assignment.Role),
        ];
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
                trigger: AutoFailoverTrigger,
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
            return await RotateUnderGateAsync(request, trigger, cancellationToken);
        }
        finally
        {
            _rotationGate.Release();
        }
    }

    public void Dispose() => _rotationGate.Dispose();

    private bool IsRotatableKey(CiRoleAssignment assignment) =>
        assignment.HasKey && assignment.Role.KeySecret is not null && laneCatalog.IsKeyedNow(assignment.Role);

    private async Task PublishLimitEventAsync(
        string eventType,
        RosterEntry entry,
        UsageLimit limit,
        CiAutomationOptions policy,
        CiAccountSearch search,
        CancellationToken cancellationToken)
    {
        AccountEmail? nextPick = await SelectNextCiAccountAsync(
            search with
            {
                ActiveHolders = await holderReader.ReadActiveHoldersAsync(cancellationToken),
                Excluded = new HashSet<AccountEmail> { entry.Email },
                ConflictPolicy = policy.AvoidLocalLiveHolders ? ConflictPolicy.AvoidLiveHolders : ConflictPolicy.AllowOverlap,
            },
            cancellationToken);
        _ = eventBus.Publish(eventType, new JsonObject
        {
            ["account"] = entry.Email.Value,
            ["percent"] = limit.Percent,
            ["threshold"] = policy.RotateThresholdPercent,
            ["window"] = limit.Label,
            ["roles"] = new JsonArray([.. entry.CiRoles.Select(static assignment => (JsonNode)assignment.Role.Prefix)]),
            ["nextCiPick"] = nextPick?.Value,
            ["apiKeyAutoRotationEnabled"] = policy.ApiKeyAutoRotationEnabled,
            ["oauthCiAutoRotationEnabled"] = policy.OAuthCiAutoRotationEnabled,
        });
    }

    private async Task<SmartRotateResult> RotateUnderGateAsync(SmartRotateRequest request, string trigger, CancellationToken cancellationToken)
    {
        DateTimeOffset now = clock.GetUtcNow();
        CiAutomationOptions policy = Policy;
        Roster roster = await rosterFile.ReadAsync(cancellationToken);
        IReadOnlyList<FleetHolder> activeHolders = await holderReader.ReadActiveHoldersAsync(cancellationToken);
        bool avoidLive = !request.AllowLiveOverlap && (request.AvoidLiveHolders ?? policy.AvoidLocalLiveHolders);

        Result<WriteKeying, string> keying = await laneCatalog.KeyingForWriteAsync(cancellationToken);
        if (keying.IsFailure)
        {
            return Refuse(request, "CatalogUnreadable", keying.Error);
        }

        RotationContext context = new(
            request,
            trigger,
            policy,
            new CiAccountSearch(roster, now)
            {
                ActiveHolders = activeHolders,
                ConflictPolicy = avoidLive ? ConflictPolicy.AvoidLiveHolders : ConflictPolicy.AllowOverlap,
            },
            keying.Value);

        LaneCatalog? catalog = laneCatalog.Snapshot.Catalog;
        ILookup<bool, ResolvedRoleTarget> byListing = ResolveTargetRoles(roster, request, policy, now)
            .ToLookup(target => catalog is null || laneCatalog.IsListed(target.Role, catalog));
        List<string> unlisted = [.. byListing[false].Select(static target => target.Role.Prefix)];
        List<ResolvedRoleTarget> targets = [.. byListing[true].Where(target => context.MayWriteToken(target) || context.MayWriteKey(target))];
        if (targets.Count == 0)
        {
            return await NothingToRotateAsync(context, unlisted, cancellationToken);
        }

        if (CurrentAccountMismatch(request, targets) is SmartRotateResult mismatch)
        {
            return mismatch;
        }

        Result<RotationPlan, SmartRotateResult> planned = await PlanAsync(context, targets, cancellationToken);
        if (planned.IsFailure)
        {
            return planned.Error;
        }

        Result<RotationDestination, SmartRotateResult> chosen = await ChooseDestinationAsync(context, planned.Value, cancellationToken);
        if (chosen.IsFailure)
        {
            return chosen.Error;
        }

        return request.DryRun
            ? DryRunResult(planned.Value, chosen.Value, unlisted)
            : await RotateAsync(context, planned.Value, chosen.Value, unlisted, cancellationToken);
    }

    private SmartRotateResult Refuse(
        SmartRotateRequest request,
        string code,
        string message,
        AccountEmail? target = null,
        IReadOnlyList<string>? skippedRoles = null)
    {
        diagnostics.RecordRefusal(nameof(CiFailoverCoordinator), code, message);
        return Unrotated(request, message, target, skippedRoles) with { Refusal = code };
    }

    private static SmartRotateResult Unrotated(
        SmartRotateRequest request,
        string message,
        AccountEmail? target = null,
        IReadOnlyList<string>? skippedRoles = null) =>
        new(request.DryRun, target?.Value, [], 0, skippedRoles ?? [], 0, 0, RateLimited: false, message);

    private static SmartRotateResult DryRunResult(RotationPlan plan, RotationDestination destination, IReadOnlyList<string> unlisted)
    {
        string account = destination.Account.Email.Value;
        return new SmartRotateResult(
            DryRun: true,
            account,
            plan.RolePrefixes,
            plan.RolePrefixes.Count,
            unlisted,
            0,
            0,
            RateLimited: false,
            $"Dry run: would rotate {plan.RolePrefixes.Count} role(s) to {account}.");
    }

    private async Task<SmartRotateResult> NothingToRotateAsync(RotationContext context, List<string> unlisted, CancellationToken cancellationToken)
    {
        if (unlisted.Count > 0)
        {
            string message = "Skipped unlisted CI role(s) not in the lane catalog or extraTokenSecrets: " + string.Join(", ", unlisted) + ".";
            diagnostics.RecordRefusal(nameof(CiFailoverCoordinator), "UnlistedCiRole", message);
            return Unrotated(context.Request, message, skippedRoles: unlisted);
        }

        AccountEmail? suggested = await SelectNextCiAccountAsync(context.Search, cancellationToken);
        return Unrotated(context.Request, "No CI roles need rotation right now.", suggested);
    }

    private SmartRotateResult? CurrentAccountMismatch(SmartRotateRequest request, List<ResolvedRoleTarget> targets)
    {
        if (request.ExpectedCurrentAccount is not AccountEmail expected)
        {
            return null;
        }

        foreach (ResolvedRoleTarget target in targets)
        {
            if (target.Holders.FirstOrDefault(holder => holder.Email != expected) is RosterEntry mismatch)
            {
                return Refuse(
                    request,
                    "CurrentAccountMismatch",
                    $"Role {target.Role.Prefix} is currently held by {mismatch.Email.Value}, not expected {expected.Value}.");
            }
        }

        return null;
    }

    private async Task<Result<RotationPlan, SmartRotateResult>> PlanAsync(
        RotationContext context,
        List<ResolvedRoleTarget> targets,
        CancellationToken cancellationToken)
    {
        List<string> rolePrefixes = [.. targets.Select(static target => target.Role.Prefix)];
        bool writesToken = targets.Any(context.MayWriteToken);
        bool wantsKey = targets.Any(context.MayWriteKey);
        if (wantsKey && context.Keying.KeyHalfRefusal is string keyHalfRefusal)
        {
            return Result<RotationPlan, SmartRotateResult>.Failure(
                Refuse(context.Request, "CatalogUnreadable", keyHalfRefusal, skippedRoles: rolePrefixes));
        }

        HashSet<CiRole> keyRoles = [.. targets.Where(context.MayWriteKey).Select(static target => target.Role)];
        if (wantsKey && context.IsAutoFailover)
        {
            (HashSet<string> runningOrgs, bool rateLimited, string? error) =
                await CheckAutoFailoverCostGatesAsync(keyRoles, cancellationToken);
            if (rateLimited)
            {
                return Result<RotationPlan, SmartRotateResult>.Failure(
                    Refuse(context.Request, "CostGateUnreadable", error ?? GhApiReader.RateLimitMessage, skippedRoles: rolePrefixes) with { RateLimited = true });
            }

            if (runningOrgs.Count == 0 && !writesToken)
            {
                string message = error ?? $"Skipped unattended API key rotation: {ConfigurationSwitchCatalog.Default.CostGate.Name} is not true (fail-closed).";
                return Result<RotationPlan, SmartRotateResult>.Failure(
                    Refuse(context.Request, "CostGateDisabled", message, skippedRoles: rolePrefixes));
            }

            keyRoles.RemoveWhere(role => role.Scope != CiSecretScope.Organization || !runningOrgs.Contains(role.Owner));
        }

        return writesToken || keyRoles.Count > 0
            ? Result<RotationPlan, SmartRotateResult>.Success(new RotationPlan(targets, rolePrefixes, writesToken, keyRoles))
            : Result<RotationPlan, SmartRotateResult>.Failure(
                Unrotated(context.Request, "No CI roles have permitted secret halves to rotate.", skippedRoles: rolePrefixes));
    }

    private async Task<Result<RotationDestination, SmartRotateResult>> ChooseDestinationAsync(
        RotationContext context,
        RotationPlan plan,
        CancellationToken cancellationToken)
    {
        Result<AccountEmail, SmartRotateResult> chosen = await ChooseAccountAsync(context, plan, cancellationToken);
        if (chosen.IsFailure)
        {
            return Result<RotationDestination, SmartRotateResult>.Failure(chosen.Error);
        }

        if (context.Search.Roster.Find(chosen.Value) is not RosterEntry account)
        {
            return Result<RotationDestination, SmartRotateResult>.Failure(
                Unrotated(context.Request, chosen.Value.Value + " is not on the roster.", chosen.Value) with { Refusal = "NotOnRoster" });
        }

        string? token = null;
        if (plan.WritesToken)
        {
            Result<string?, string> read = await secretStore.ReadRecordedAsync(account, SecretKind.CiToken, cancellationToken);
            if (read.IsFailure || string.IsNullOrWhiteSpace(read.Value))
            {
                string message = read.IsFailure ? read.Error : $"No CI token is stored for {account.Email.Value}.";
                return Result<RotationDestination, SmartRotateResult>.Failure(Refuse(context.Request, "NoStoredToken", message, account.Email));
            }

            token = read.Value;
        }

        if (plan.KeyRoles.Count == 0)
        {
            return Result<RotationDestination, SmartRotateResult>.Success(new RotationDestination(account, token, Key: null));
        }

        Result<string, SmartRotateResult> key = await ReadSendableKeyAsync(context, plan, account, cancellationToken);
        return key.IsFailure
            ? Result<RotationDestination, SmartRotateResult>.Failure(key.Error)
            : Result<RotationDestination, SmartRotateResult>.Success(new RotationDestination(account, token, key.Value));
    }

    private async Task<Result<AccountEmail, SmartRotateResult>> ChooseAccountAsync(
        RotationContext context,
        RotationPlan plan,
        CancellationToken cancellationToken)
    {
        CiAccountSearch search = context.Search;
        if (context.Request.ExplicitTargetAccount is AccountEmail requested)
        {
            if (search.ConflictPolicy != ConflictPolicy.AvoidLiveHolders || !BurnOrderPlanner.IsHeldByOnlineHolder(requested, search.ActiveHolders))
            {
                return Result<AccountEmail, SmartRotateResult>.Success(requested);
            }

            IReadOnlyList<string> heldOn = FleetHolderReader.DescribeHoldersFor(requested, search.ActiveHolders);
            string conflict = $"{requested.Value} is held live on {string.Join(", ", heldOn)}. Switch that side off it first, or pass allowLiveOverlap=true.";
            return Result<AccountEmail, SmartRotateResult>.Failure(
                Refuse(context.Request, "LiveHolderConflict", conflict, requested) with { ActiveHolders = heldOn });
        }

        AccountEmail? next = await SelectNextCiAccountAsync(
            search with
            {
                Excluded = plan.Targets.SelectMany(static target => target.Holders).Select(static holder => holder.Email).ToHashSet(),
                RequireKey = plan.KeyRoles.Count > 0,
                RequireToken = plan.WritesToken,
            },
            cancellationToken);
        return next is AccountEmail found
            ? Result<AccountEmail, SmartRotateResult>.Success(found)
            : Result<AccountEmail, SmartRotateResult>.Failure(Refuse(
                context.Request,
                "NoEligibleCiAccount",
                "No eligible non-local burn-order account with stored CI credentials is available for rotation.",
                skippedRoles: plan.RolePrefixes));
    }

    private async Task<Result<string, SmartRotateResult>> ReadSendableKeyAsync(
        RotationContext context,
        RotationPlan plan,
        RosterEntry account,
        CancellationToken cancellationToken)
    {
        AccountEmail email = account.Email;
        Result<string?, string> read = await secretStore.ReadRecordedAsync(account, SecretKind.ConsoleApiKey, cancellationToken);
        if (read.IsFailure || string.IsNullOrWhiteSpace(read.Value))
        {
            string message = read.IsFailure ? read.Error : $"No Console API key is stored for {email.Value}.";
            return Result<string, SmartRotateResult>.Failure(Refuse(context.Request, "NoConsoleKey", message, email));
        }

        ExtraUsageState? extraUsage = quota.MergedFor(email)?.Merged.ExtraUsage;
        CostSettingsAnswer recordedAnswer = account.CostSettingsConfirmedOn is not null
            ? new CostSettingsAnswer(CostSetting.Off, CostSetting.Off)
            : CostSettingsAnswer.None;
        if (CostGate.Check(email, recordedAnswer, extraUsage) is CostGateRefusal costRefusal)
        {
            return RefuseKey(costRefusal.Code, costRefusal.Message);
        }

        if (extraUsage is null)
        {
            return RefuseKey(
                CostGate.Unconfirmed,
                $"Extra usage is unverified for {email.Value} (no usage read yet). Refresh usage and confirm extra usage is off before its key is sent.");
        }

        return ApiCreditPool.IsExhausted(account, context.Search.Now)
            ? RefuseKey("ApiCreditExhausted", $"API credit is exhausted for {email.Value}, so its key was not sent.")
            : Result<string, SmartRotateResult>.Success(read.Value);

        Result<string, SmartRotateResult> RefuseKey(string code, string message) =>
            Result<string, SmartRotateResult>.Failure(Refuse(context.Request, code, message, email, plan.RolePrefixes));
    }

    private async Task<SmartRotateResult> RotateAsync(
        RotationContext context,
        RotationPlan plan,
        RotationDestination destination,
        IReadOnlyList<string> unlisted,
        CancellationToken cancellationToken)
    {
        AccountEmail account = destination.Account.Email;
        List<CiRole> targetRoles = [.. plan.Targets.Select(static target => target.Role)];
        Result<RotationWriteOutcome, AssignRefusal> held = await assignJobs.HoldingAllAsync(
            targetRoles,
            () => ExecuteWritesAsync(context, plan, destination, cancellationToken));
        if (held.IsFailure)
        {
            return Refuse(context.Request, held.Error.Code, held.Error.Message, account, plan.RolePrefixes);
        }

        RotationWriteOutcome outcome = held.Value;
        int requeuedRuns = 0;
        IReadOnlyList<string>? requeueErrors = null;
        bool shouldRequeue = context.Request.RequeueFailedRuns ?? context.Policy.RequeueLimitFailedRuns;
        if (shouldRequeue && outcome.RotatedRoles.Count > 0 && !outcome.RateLimited)
        {
            RequeueSummary requeue = await requeueService.RequeueLimitFailedRunsAsync(
                configuration.LaneRepositories,
                GhActionsRequeueService.DefaultFailureWindow,
                cancellationToken);
            requeuedRuns = requeue.RequeuedRuns.Count;
            requeueErrors = requeue.Errors.Count > 0 ? requeue.Errors : null;
        }

        string message = "No CI roles were rotated.";
        if (outcome.RotatedRoles.Count > 0)
        {
            message = $"Rotated {outcome.RotatedRoles.Count} role(s) to {account.Value}"
                + (requeuedRuns > 0 ? $" and requeued {requeuedRuns} failed run(s)." : ".");
            _ = eventBus.Publish(AppEventTypes.CiRotated, new JsonObject
            {
                ["trigger"] = context.Trigger,
                ["targetAccount"] = account.Value,
                ["rotatedRoles"] = new JsonArray([.. outcome.RotatedRoles.Select(static role => (JsonNode)role)]),
                ["requeuedRuns"] = requeuedRuns,
            });
        }

        return new SmartRotateResult(
            DryRun: false,
            account.Value,
            outcome.RotatedRoles,
            outcome.RotatedRoles.Count,
            [.. unlisted, .. outcome.SkippedRoles],
            requeuedRuns,
            outcome.Failed,
            outcome.RateLimited,
            message,
            RequeueErrors: requeueErrors);
    }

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
