using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Routing;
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
    IReadOnlyList<CiRole>? TargetRoles = null,
    double? SourceWorstUsedPercent = null);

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

internal sealed record CiFailoverSignals(AppEventBus EventBus, AppTelemetry Telemetry, DiagnosticsRingBuffer Diagnostics);

internal sealed partial class CiFailoverRunner(
    ClaudeCodeAccountRotationConfiguration configuration,
    FleetRuntimeConfig runtimeConfig,
    CiSecretServices ci,
    FleetHolderReader holderReader,
    GhActionsRequeuer requeueService,
    CiFailoverSignals signals,
    ILogger<CiFailoverRunner> logger) : IDisposable
{
    private const string AutoFailoverTrigger = "auto_failover";
    private const string NoEligibleCiAccount = "NoEligibleCiAccount";

    internal static readonly TimeSpan AutoRetryBackoff = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _rotationGate = new(1, 1);
    private readonly Dictionary<CiRole, DateTimeOffset> _overlapCooldowns = [];
    private readonly LatchState _latches = new(ci.RosterFile, signals.EventBus);

    public CiAutomationOptions Policy => runtimeConfig.CiAutomation;

    public async Task HandleAsync(AppEvent evt, CancellationToken cancellationToken)
    {
        if (evt.Type != AppEventTypes.QuotaUpdated
            || (evt.Payload["source"]?.GetValue<string>() == AppEvent.StatuslineSource && !Policy.StatuslineFailoverEnabled)
            || AccountEmail.Parse(evt.Payload["account"]?.GetValue<string>() ?? string.Empty) is not { IsSuccess: true } parsed
            || ci.Quota.MergedFor(parsed.Value)?.Merged is not UsageSnapshot snapshot)
        {
            return;
        }

        _ = await EvaluateAccountAsync(parsed.Value, snapshot, cancellationToken);
    }

    public async Task<SmartRotateResult?> EvaluateAccountAsync(
        AccountEmail account,
        UsageSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        DateTimeOffset now = ci.Clock.GetUtcNow();
        Roster roster = await ci.RosterFile.ReadAsync(cancellationToken);
        RosterEntry? entry = roster.Find(account);
        if (entry is null || !entry.CiRoles.Any())
        {
            _latches.ClearAccount(account.Value);
            return null;
        }

        CiAutomationOptions policy = Policy;
        ThresholdBreach? breach = ProactiveRotationPolicy.EvaluateThreshold(
            snapshot.Limits, now, policy.EffectiveFiveHourThresholdPercent, policy.EffectiveSevenDayThresholdPercent);
        if (breach is null)
        {
            return null;
        }

        string eventType = breach.IsExhausted ? AppEventTypes.CiExhausted : AppEventTypes.CiThresholdHit;
        if (_latches.TryLatchEvent(account.Value, breach.WindowLabel, breach.ResetsAt, eventType, now))
        {
            await PublishLimitEventAsync(eventType, entry, breach, policy, new CiAccountSearch(roster, now), cancellationToken);
        }

        List<CiRole> autoEligibleRoles = await AutoRotatableRolesAsync(entry, policy, cancellationToken);
        if (autoEligibleRoles.Count == 0)
        {
            return null;
        }

        if (!_latches.TryBeginAutoRotation(account.Value, breach.WindowLabel, breach.ResetsAt, now))
        {
            return null;
        }

        SmartRotateResult result;
        try
        {
            result = await SmartRotateAsync(
                new SmartRotateRequest(
                    AvoidLiveHolders: true,
                    AllowLiveOverlap: policy.AllowOverlapFallback,
                    RequeueFailedRuns: policy.RequeueLimitFailedRuns,
                    DryRun: false,
                    Force: true,
                    SourceAccount: account,
                    AllowTokenWrites: policy.OAuthCiAutoRotationEnabled,
                    AllowKeyWrites: policy.ApiKeyAutoRotationEnabled,
                    TargetRoles: autoEligibleRoles,
                    SourceWorstUsedPercent: UsageAlerts.Open(snapshot.Limits, now).Max(static limit => limit.Percent)),
                trigger: AutoFailoverTrigger,
                cancellationToken: cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _latches.RecordAutoRotationOutcome(account.Value, breach.WindowLabel, breach.ResetsAt, succeeded: false, now);
            PublishFailure(account, breach, exception.GetType().Name, failed: 1);
            throw;
        }

        if (result.Refusal is not null || result.Failed > 0)
        {
            PublishFailure(account, breach, result.Refusal, result.Failed, result.Message);
        }

        bool succeeded = RotatedEveryRole(result);
        if (succeeded && !await StillHoldsRotatedHalvesAsync(account, autoEligibleRoles, policy, cancellationToken))
        {
            _latches.ClearAccount(account.Value);
        }
        else
        {
            _latches.RecordAutoRotationOutcome(account.Value, breach.WindowLabel, breach.ResetsAt, succeeded, now);
        }

        return result;
    }

    private void PublishFailure(AccountEmail account, ThresholdBreach breach, string? refusal, int failed, string? reason = null)
    {
        if (!_latches.TryLatchFailure(account.Value, breach, refusal))
        {
            return;
        }

        if (refusal == NoEligibleCiAccount)
        {
            _ = signals.EventBus.Publish(AppEventTypes.FleetExhausted, new JsonObject
            {
                ["account"] = account.Value,
                ["targetAccount"] = null,
                ["trigger"] = AutoFailoverTrigger,
                ["reason"] = reason,
            });
        }

        _ = signals.EventBus.Publish(AppEventTypes.CiRotationFailed, new JsonObject
        {
            ["account"] = account.Value,
            ["trigger"] = AutoFailoverTrigger,
            ["refusal"] = refusal,
            ["failed"] = failed,
        });
    }

    private async Task<List<CiRole>> AutoRotatableRolesAsync(
        RosterEntry entry,
        CiAutomationOptions policy,
        CancellationToken cancellationToken)
    {
        Func<CiRole, bool> isKeyed = ci.LaneCatalog.IsKeyedNow;
        if (policy.ApiKeyAutoRotationEnabled
            && entry.CiRoles.Any(static assignment => assignment.HasKey && assignment.Role.KeySecret is not null))
        {
            Result<WriteKeying, string> keying = await ci.LaneCatalog.KeyingForWriteAsync(cancellationToken);
            isKeyed = keying.IsSuccess && keying.Value.KeyHalfRefusal is null
                ? keying.Value.IsKeyed
                : static _ => false;
        }

        return
        [
            .. entry.CiRoles
                .Where(assignment => (policy.OAuthCiAutoRotationEnabled && assignment.HasToken)
                    || (policy.ApiKeyAutoRotationEnabled && IsRotatableKey(assignment, isKeyed)))
                .Select(static assignment => assignment.Role),
        ];
    }

    private static bool RotatedEveryRole(SmartRotateResult result) =>
        result is { RotatedCount: > 0, Failed: 0, SkippedRoles.Count: 0, Refusal: null, RateLimited: false };

    private async Task<bool> StillHoldsRotatedHalvesAsync(
        AccountEmail account,
        List<CiRole> rotatedRoles,
        CiAutomationOptions policy,
        CancellationToken cancellationToken)
    {
        Roster roster = await ci.RosterFile.ReadAsync(cancellationToken);
        return roster.Find(account) is RosterEntry entry
            && (await AutoRotatableRolesAsync(entry, policy, cancellationToken)).Exists(rotatedRoles.Contains);
    }

    public async Task<SmartRotateResult> SmartRotateAsync(
        SmartRotateRequest request,
        string trigger = "smart_rotate",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using Activity? activity = signals.Telemetry.StartActivity("ci.smart_rotate");
        activity?.SetTag("ci.trigger", trigger);
        activity?.SetTag("ci.dry_run", request.DryRun);

        long startStamp = Stopwatch.GetTimestamp();
        string requestedTarget = request.ExplicitTargetAccount is AccountEmail explicitTarget
            ? signals.Telemetry.AccountTag(explicitTarget.Value)
            : "-";
        LogSmartRotateStarted(trigger, request.DryRun, request.Force, requestedTarget);

        await _rotationGate.WaitAsync(cancellationToken);
        try
        {
            SmartRotateResult result = await RotateUnderGateAsync(request, trigger, cancellationToken);
            double elapsedMs = Math.Round(Stopwatch.GetElapsedTime(startStamp).TotalMilliseconds, 2);
            string resolvedTarget = !string.IsNullOrWhiteSpace(result.TargetAccount)
                ? signals.Telemetry.AccountTag(result.TargetAccount)
                : "-";
            SmartRotateTally tally = new(result.RotatedCount, result.SkippedRoles.Count, result.Failed, result.Refusal ?? "-");
            LogSmartRotateCompleted(
                trigger,
                request.DryRun,
                request.Force,
                resolvedTarget,
                tally,
                elapsedMs);
            return result;
        }
        finally
        {
            _rotationGate.Release();
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Smart rotate started trigger={Trigger} dryRun={DryRun} force={Force} targetAccount={TargetAccount}")]
    private partial void LogSmartRotateStarted(
        string trigger,
        bool dryRun,
        bool force,
        string targetAccount);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Smart rotate completed trigger={Trigger} dryRun={DryRun} force={Force} targetAccount={TargetAccount} {Tally} elapsedMs={ElapsedMs}")]
    private partial void LogSmartRotateCompleted(
        string trigger,
        bool dryRun,
        bool force,
        string targetAccount,
        SmartRotateTally tally,
        double elapsedMs);

    private sealed record SmartRotateTally(int Rotated, int Skipped, int Failed, string Refusal)
    {
        public override string ToString() => string.Create(
            CultureInfo.InvariantCulture,
            $"rotatedCount={Rotated} skippedCount={Skipped} failed={Failed} refusal={Refusal}");
    }

    private static bool IsRotatableKey(CiRoleAssignment assignment, Func<CiRole, bool> isKeyed) =>
        assignment.HasKey && assignment.Role.KeySecret is not null && isKeyed(assignment.Role);

    private async Task PublishLimitEventAsync(
        string eventType,
        RosterEntry entry,
        ThresholdBreach limit,
        CiAutomationOptions policy,
        CiAccountSearch search,
        CancellationToken cancellationToken)
    {
        AccountEmail? nextPick = await SelectNextCiAccountAsync(
            search with
            {
                ActiveHolders = await holderReader.ReadActiveHoldersAsync(cancellationToken),
                Excluded = new HashSet<AccountEmail> { entry.Email },
                ConflictPolicy = CiSpareRules.From(policy).Conflict,
            },
            cancellationToken);
        _ = signals.EventBus.Publish(eventType, new JsonObject
        {
            ["account"] = entry.Email.Value,
            ["percent"] = limit.Percent,
            ["threshold"] = limit.ThresholdPercent,
            ["window"] = limit.WindowLabel,
            ["roles"] = new JsonArray([.. entry.CiRoles.Select(static assignment => (JsonNode)assignment.Role.Prefix)]),
            ["nextCiPick"] = nextPick?.Value,
            ["apiKeyAutoRotationEnabled"] = policy.ApiKeyAutoRotationEnabled,
            ["oauthCiAutoRotationEnabled"] = policy.OAuthCiAutoRotationEnabled,
        });
    }

    private async Task<SmartRotateResult> RotateUnderGateAsync(SmartRotateRequest request, string trigger, CancellationToken cancellationToken)
    {
        DateTimeOffset now = ci.Clock.GetUtcNow();
        CiAutomationOptions policy = Policy;
        if (string.Equals(trigger, AutoFailoverTrigger, StringComparison.Ordinal))
        {
            request = request with
            {
                AllowLiveOverlap = request.AllowLiveOverlap && policy.AllowOverlapFallback,
                AllowTokenWrites = request.AllowTokenWrites && policy.OAuthCiAutoRotationEnabled,
                AllowKeyWrites = request.AllowKeyWrites && policy.ApiKeyAutoRotationEnabled,
            };
        }

        Roster roster = await ci.RosterFile.ReadAsync(cancellationToken);
        IReadOnlyList<FleetHolder> activeHolders = await holderReader.ReadActiveHoldersAsync(cancellationToken);
        bool avoidLive = !request.AllowLiveOverlap && (request.AvoidLiveHolders ?? policy.AvoidLocalLiveHolders);

        Result<WriteKeying, string> keying = await ci.LaneCatalog.KeyingForWriteAsync(cancellationToken);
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
                ConflictPolicy = CiSpareRules.From(policy with { AvoidLocalLiveHolders = avoidLive }).Conflict,
            },
            keying.Value);

        LaneCatalog? catalog = ci.LaneCatalog.Snapshot.Catalog;
        ILookup<bool, ResolvedRoleTarget> byListing = ResolveTargetRoles(roster, request, policy, now)
            .ToLookup(target => catalog is null || ci.LaneCatalog.IsListed(target.Role, catalog));
        List<string> skipped = [.. byListing[false].Select(static target => target.Role.Prefix)];
        List<ResolvedRoleTarget> targets = [.. byListing[true].Where(target => context.MayWriteToken(target) || context.MayWriteKey(target))];
        if (targets.Count == 0)
        {
            return await NothingToRotateAsync(context, skipped, cancellationToken);
        }

        ApplyOverlapCooldown(context, targets, skipped);
        if (targets.Count == 0)
        {
            return Unrotated(request, "CI roles are still in the overlap cooldown.", skippedRoles: skipped);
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
            ? DryRunResult(planned.Value, chosen.Value, skipped)
            : await RotateAsync(context, planned.Value, chosen.Value, skipped, cancellationToken);
    }

    private void ApplyOverlapCooldown(RotationContext context, List<ResolvedRoleTarget> targets, List<string> skipped)
    {
        if (!context.IsAutoFailover || _overlapCooldowns.Count == 0)
        {
            return;
        }

        foreach (CiRole role in _overlapCooldowns.Where(pair => pair.Value <= context.Search.Now).Select(static pair => pair.Key).ToList())
        {
            _overlapCooldowns.Remove(role);
        }

        skipped.AddRange(targets.Where(target => _overlapCooldowns.ContainsKey(target.Role)).Select(static target => target.Role.Prefix));
        targets.RemoveAll(target => _overlapCooldowns.ContainsKey(target.Role));
    }

    private SmartRotateResult Refuse(
        SmartRotateRequest request,
        string code,
        string message,
        AccountEmail? target = null,
        IReadOnlyList<string>? skippedRoles = null)
    {
        signals.Diagnostics.RecordRefusal(nameof(CiFailoverRunner), code, message);
        return Unrotated(request, message, target, skippedRoles) with { Refusal = code };
    }

    private static SmartRotateResult Unrotated(
        SmartRotateRequest request,
        string message,
        AccountEmail? target = null,
        IReadOnlyList<string>? skippedRoles = null) =>
        new(request.DryRun, target?.Value, [], 0, skippedRoles ?? [], 0, 0, RateLimited: false, message);

    private static SmartRotateResult DryRunResult(RotationPlan plan, RotationDestination destination, IReadOnlyList<string> skipped)
    {
        string account = destination.Account.Email.Value;
        return new SmartRotateResult(
            DryRun: true,
            account,
            plan.RolePrefixes,
            plan.RolePrefixes.Count,
            skipped,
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
            signals.Diagnostics.RecordRefusal(nameof(CiFailoverRunner), "UnlistedCiRole", message);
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
        HashSet<CiRole> keyRoles = [.. targets.Where(context.MayWriteKey).Select(static target => target.Role)];
        if (keyRoles.Count > 0 && context.Keying.KeyHalfRefusal is string keyHalfRefusal)
        {
            return Result<RotationPlan, SmartRotateResult>.Failure(
                Refuse(context.Request, "CatalogUnreadable", keyHalfRefusal, skippedRoles: rolePrefixes));
        }

        if (keyRoles.Count > 0 && context.IsAutoFailover)
        {
            (HashSet<string> runningOrgs, bool rateLimited, string? error) =
                await CheckAutoFailoverCostGatesAsync(keyRoles, cancellationToken);
            if (rateLimited)
            {
                return Result<RotationPlan, SmartRotateResult>.Failure(
                    Refuse(context.Request, "CostGateUnreadable", error ?? IGhApiReader.RateLimitMessage, skippedRoles: rolePrefixes) with { RateLimited = true });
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
        Result<RotationChoice, SmartRotateResult> chosen = await ChooseAccountAsync(context, plan, cancellationToken);
        if (chosen.IsFailure)
        {
            return Result<RotationDestination, SmartRotateResult>.Failure(chosen.Error);
        }

        if (context.Search.Roster.Find(chosen.Value.Email) is not RosterEntry account)
        {
            return Result<RotationDestination, SmartRotateResult>.Failure(
                Unrotated(context.Request, chosen.Value.Email.Value + " is not on the roster.", chosen.Value.Email) with { Refusal = "NotOnRoster" });
        }

        string? token = null;
        if (plan.WritesToken)
        {
            Result<string?, string> read = await ci.Store.ReadRecordedAsync(account, SecretKind.CiToken, cancellationToken);
            if (read.IsFailure || string.IsNullOrWhiteSpace(read.Value))
            {
                string message = read.IsFailure ? read.Error : $"No CI token is stored for {account.Email.Value}.";
                return Result<RotationDestination, SmartRotateResult>.Failure(Refuse(context.Request, "NoStoredToken", message, account.Email));
            }

            token = read.Value;
        }

        if (plan.KeyRoles.Count == 0)
        {
            return Result<RotationDestination, SmartRotateResult>.Success(new RotationDestination(account, token, null, chosen.Value.UsedOverlapFallback));
        }

        Result<string, SmartRotateResult> key = await ReadSendableKeyAsync(context, plan, account, cancellationToken);
        return key.IsFailure
            ? Result<RotationDestination, SmartRotateResult>.Failure(key.Error)
            : Result<RotationDestination, SmartRotateResult>.Success(new RotationDestination(account, token, key.Value, chosen.Value.UsedOverlapFallback));
    }

    private async Task<Result<RotationChoice, SmartRotateResult>> ChooseAccountAsync(
        RotationContext context,
        RotationPlan plan,
        CancellationToken cancellationToken)
    {
        CiAccountSearch search = context.Search;
        if (context.Request.ExplicitTargetAccount is AccountEmail requested)
        {
            if (search.ConflictPolicy != ConflictPolicy.AvoidLiveHolders || !BurnOrderPlanner.IsHeldByOnlineHolder(requested, search.ActiveHolders))
            {
                return Result<RotationChoice, SmartRotateResult>.Success(new RotationChoice(requested, false));
            }

            IReadOnlyList<string> heldOn = FleetHolderReader.DescribeHoldersFor(requested, search.ActiveHolders);
            string conflict = $"{requested.Value} is held live on {string.Join(", ", heldOn)}. Switch that side off it first, or pass allowLiveOverlap=true.";
            return Result<RotationChoice, SmartRotateResult>.Failure(
                Refuse(context.Request, "LiveHolderConflict", conflict, requested) with { ActiveHolders = heldOn });
        }

        ProactiveSelectionResult selection = await SelectCiTargetAsync(
            search with
            {
                Excluded = plan.Targets.SelectMany(static target => target.Holders).Select(static holder => holder.Email).ToHashSet(),
                RequireKey = plan.KeyRoles.Count > 0,
                RequireToken = plan.WritesToken,
            },
            context.Policy,
            allowOverlapFallback: context.IsAutoFailover && context.Request.AllowLiveOverlap,
            context.Request.SourceWorstUsedPercent,
            cancellationToken);
        if (selection.UsedOverlapFallback)
        {
            _ = signals.EventBus.Publish(AppEventTypes.OverlapFallbackUsed, new JsonObject
            {
                ["account"] = context.Request.SourceAccount?.Value,
                ["targetAccount"] = selection.TargetAccount?.Value,
                ["trigger"] = context.Trigger,
                ["reason"] = selection.Reason,
            });
        }

        return selection.TargetAccount is AccountEmail found
            ? Result<RotationChoice, SmartRotateResult>.Success(new RotationChoice(found, selection.UsedOverlapFallback))
            : Result<RotationChoice, SmartRotateResult>.Failure(Refuse(
                context.Request,
                NoEligibleCiAccount,
                selection.Reason,
                skippedRoles: plan.RolePrefixes));
    }

    private async Task<Result<string, SmartRotateResult>> ReadSendableKeyAsync(
        RotationContext context,
        RotationPlan plan,
        RosterEntry account,
        CancellationToken cancellationToken)
    {
        AccountEmail email = account.Email;
        Result<string?, string> read = await ci.Store.ReadRecordedAsync(account, SecretKind.ConsoleApiKey, cancellationToken);
        if (read.IsFailure || string.IsNullOrWhiteSpace(read.Value))
        {
            string message = read.IsFailure ? read.Error : $"No Console API key is stored for {email.Value}.";
            return Result<string, SmartRotateResult>.Failure(Refuse(context.Request, "NoConsoleKey", message, email));
        }

        ExtraUsageState? extraUsage = ci.Quota.MergedFor(email)?.Merged.ExtraUsage;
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
        IReadOnlyList<string> skipped,
        CancellationToken cancellationToken)
    {
        AccountEmail account = destination.Account.Email;
        List<CiRole> targetRoles = [.. plan.Targets.Select(static target => target.Role)];
        Result<RotationWriteOutcome, AssignRefusal> held = await ci.AssignJobs.HoldingAllAsync(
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
                GhActionsRequeuer.DefaultFailureWindow,
                cancellationToken);
            requeuedRuns = requeue.RequeuedRuns.Count;
            requeueErrors = requeue.Errors.Count > 0 ? requeue.Errors : null;
        }

        string message = "No CI roles were rotated.";
        if (outcome.RotatedRoles.Count > 0)
        {
            message = $"Rotated {outcome.RotatedRoles.Count} role(s) to {account.Value}"
                + (requeuedRuns > 0 ? $" and requeued {requeuedRuns} failed run(s)." : ".");
            _ = signals.EventBus.Publish(AppEventTypes.CiRotated, new JsonObject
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
            [.. skipped, .. outcome.SkippedRoles],
            requeuedRuns,
            outcome.Failed,
            outcome.RateLimited,
            message,
            RequeueErrors: requeueErrors);
    }

    public void Dispose()
    {
        _latches.Dispose();
        _rotationGate.Dispose();
    }

    private sealed class LatchState : IDisposable
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<LatchKey, (DateTimeOffset? ResetsAt, string Level)> _emittedLatches = new(LatchKeyComparer.Instance);
        private readonly Dictionary<LatchKey, (DateTimeOffset? ResetsAt, string? Refusal)> _failures = new(LatchKeyComparer.Instance);
        private readonly Dictionary<LatchKey, (DateTimeOffset? ResetsAt, bool Succeeded, DateTimeOffset LastAttemptAt)> _rotationAttempts = new(LatchKeyComparer.Instance);
        private readonly IDisposable _rosterSubscription;

        public LatchState(RosterFile rosterFile, AppEventBus eventBus)
        {
            rosterFile.AttachEventBus(eventBus);
            _rosterSubscription = rosterFile.SubscribeChanges(OnRosterChanged);
        }

        public bool TryLatchEvent(string account, string window, DateTimeOffset? resetsAt, string level, DateTimeOffset now)
        {
            LatchKey key = new(account, window);
            lock (_lock)
            {
                PruneExpiredLocked(now);
                if (_emittedLatches.TryGetValue(key, out (DateTimeOffset? ResetsAt, string Level) existing)
                    && existing.ResetsAt == resetsAt
                    && (string.Equals(existing.Level, level, StringComparison.Ordinal)
                        || string.Equals(existing.Level, AppEventTypes.CiExhausted, StringComparison.Ordinal)))
                {
                    return false;
                }

                _emittedLatches[key] = (resetsAt, level);
                return true;
            }
        }

        public bool TryLatchFailure(string account, ThresholdBreach breach, string? refusal)
        {
            LatchKey key = new(account, breach.WindowLabel);
            lock (_lock)
            {
                if (_failures.TryGetValue(key, out (DateTimeOffset? ResetsAt, string? Refusal) previous) && previous == (breach.ResetsAt, refusal))
                {
                    return false;
                }

                _failures[key] = (breach.ResetsAt, refusal);
                return true;
            }
        }

        public bool TryBeginAutoRotation(string account, string window, DateTimeOffset? resetsAt, DateTimeOffset now)
        {
            LatchKey key = new(account, window);
            lock (_lock)
            {
                PruneExpiredLocked(now);
                if (_rotationAttempts.TryGetValue(key, out (DateTimeOffset? ResetsAt, bool Succeeded, DateTimeOffset LastAttemptAt) existing)
                    && existing.ResetsAt == resetsAt
                    && (existing.Succeeded || now - existing.LastAttemptAt < AutoRetryBackoff))
                {
                    return false;
                }

                _rotationAttempts[key] = (resetsAt, Succeeded: false, now);
                return true;
            }
        }

        public void RecordAutoRotationOutcome(string account, string window, DateTimeOffset? resetsAt, bool succeeded, DateTimeOffset now)
        {
            LatchKey key = new(account, window);
            lock (_lock)
            {
                _rotationAttempts[key] = (resetsAt, succeeded, now);
                if (succeeded)
                {
                    _failures.Remove(key);
                }
            }
        }

        public void ClearAccount(string account)
        {
            lock (_lock)
            {
                ClearAccountLocked(account);
            }
        }

        public void Dispose() => _rosterSubscription.Dispose();

        private void OnRosterChanged(Roster before, Roster after, bool rolesChanged)
        {
            if (!rolesChanged)
            {
                return;
            }

            HashSet<AccountEmail> emails =
            [
                .. before.Entries.Select(static entry => entry.Email),
                .. after.Entries.Select(static entry => entry.Email),
            ];
            List<string> affected =
            [
                .. emails
                    .Where(email => RoleHalvesChanged(before.Find(email), after.Find(email)))
                    .Select(static email => email.Value),
            ];

            if (affected.Count == 0)
            {
                return;
            }

            lock (_lock)
            {
                foreach (string account in affected)
                {
                    ClearAccountLocked(account);
                }
            }
        }

        private static bool RoleHalvesChanged(RosterEntry? prior, RosterEntry? current)
        {
            IReadOnlyList<CiRoleAssignment> beforeRoles = prior?.CiRoles ?? [];
            IReadOnlyList<CiRoleAssignment> afterRoles = current?.CiRoles ?? [];
            if (beforeRoles.Count != afterRoles.Count)
            {
                return true;
            }

            foreach (CiRoleAssignment beforeRole in beforeRoles)
            {
                CiRoleAssignment? match = afterRoles.FirstOrDefault(r => r.Role.Equals(beforeRole.Role));
                if (match is null
                    || match.HasToken != beforeRole.HasToken
                    || match.HasKey != beforeRole.HasKey)
                {
                    return true;
                }
            }

            return false;
        }

        private void ClearAccountLocked(string account)
        {
            RemoveWhere(_emittedLatches, pair => string.Equals(pair.Key.Account, account, StringComparison.OrdinalIgnoreCase));
            RemoveWhere(_rotationAttempts, pair => string.Equals(pair.Key.Account, account, StringComparison.OrdinalIgnoreCase));
            RemoveWhere(_failures, pair => string.Equals(pair.Key.Account, account, StringComparison.OrdinalIgnoreCase));
        }

        private void PruneExpiredLocked(DateTimeOffset now)
        {
            RemoveWhere(_emittedLatches, pair => pair.Value.ResetsAt is DateTimeOffset resetsAt && resetsAt < now);
            RemoveWhere(_rotationAttempts, pair => pair.Value.ResetsAt is DateTimeOffset resetsAt && resetsAt < now);
            RemoveWhere(_failures, pair => pair.Value.ResetsAt is DateTimeOffset resetsAt && resetsAt < now);
        }

        private static void RemoveWhere<TValue>(Dictionary<LatchKey, TValue> latches, Func<KeyValuePair<LatchKey, TValue>, bool> matches)
        {
            foreach (LatchKey key in latches.Where(matches).Select(static pair => pair.Key).ToList())
            {
                _ = latches.Remove(key);
            }
        }
    }

    private readonly record struct LatchKey(string Account, string Window);

    private sealed class LatchKeyComparer : IEqualityComparer<LatchKey>
    {
        public static LatchKeyComparer Instance { get; } = new();

        public bool Equals(LatchKey x, LatchKey y) =>
            string.Equals(x.Account, y.Account, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Window, y.Window, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(LatchKey obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Account),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Window));
    }
}
