using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Routing;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Accounts;

internal sealed record ResolvedRoleTarget(
    CiRole Role,
    CiRoleAssignment Assignment,
    IReadOnlyList<RosterEntry> Holders)
{
    public ResolvedRoleTarget MergedWith(RosterEntry holder, CiRoleAssignment assignment) => this with
    {
        Assignment = Assignment with
        {
            TokenSetOn = Assignment.TokenSetOn ?? assignment.TokenSetOn,
            TokenSetAt = Assignment.TokenSetAt ?? assignment.TokenSetAt,
            KeySetOn = Assignment.KeySetOn ?? assignment.KeySetOn,
            KeySetAt = Assignment.KeySetAt ?? assignment.KeySetAt,
        },
        Holders = Holders.Any(held => held.Email == holder.Email) ? Holders : [.. Holders, holder],
    };
}

internal sealed record RotationContext(
    SmartRotateRequest Request,
    string Trigger,
    CiAutomationOptions Policy,
    CiAccountSearch Search,
    WriteKeying Keying)
{
    public bool IsAutoFailover => string.Equals(Trigger, CiFailoverRunner.AutoFailoverTrigger, StringComparison.Ordinal);

    public bool MayWriteToken(ResolvedRoleTarget target) => Request.AllowTokenWrites && target.Assignment.HasToken;

    public bool MayWriteKey(ResolvedRoleTarget target) =>
        Request.AllowKeyWrites && target.Assignment.HasKey && Keying.IsKeyed(target.Role) && target.Role.KeySecret is not null;
}

internal sealed record RotationPlan(
    IReadOnlyList<ResolvedRoleTarget> Targets,
    IReadOnlyList<string> RolePrefixes,
    bool WritesToken,
    IReadOnlySet<CiRole> KeyRoles);

internal sealed record RotationChoice(AccountEmail Email, bool UsedOverlapFallback, string? SelectionReason = null);

internal sealed record RotationDestination(
    RosterEntry Account,
    string? Token,
    string? Key,
    bool UsedOverlapFallback,
    string? SelectionReason = null);

internal sealed record RotationWriteOutcome(
    IReadOnlyList<string> RotatedRoles,
    IReadOnlyList<string> SkippedRoles,
    int Failed,
    bool RateLimited);

internal sealed partial class CiFailoverExecutor(
    FleetRuntimeConfig runtimeConfig,
    CiSecretServices ci,
    CiFailoverSignals signals,
    ILogger logger)
{
    private readonly ILogger _logger = logger;
    private readonly Dictionary<CiRole, DateTimeOffset> _overlapCooldowns = [];

    public async Task<AccountEmail?> SelectNextCiAccountAsync(CiAccountSearch search, CancellationToken cancellationToken) =>
        (await SelectCiTargetAsync(search, runtimeConfig.CiAutomation, allowOverlapFallback: false, sourceWorstUsedPercent: null, cancellationToken)).TargetAccount;

    public async Task<ProactiveSelectionResult> SelectCiTargetAsync(
        CiAccountSearch search,
        CiAutomationOptions policy,
        bool allowOverlapFallback,
        double? sourceWorstUsedPercent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(search);
        List<BurnCandidate> candidates = [];
        foreach (RosterEntry entry in search.Roster.Entries)
        {
            IReadOnlyList<UsageLimit> limits = ci.Quota.MergedLimitsFor(entry.Email);
            RefreshFailureReason refreshFailure = ci.Quota.DisqualifyingFailureFor(entry.Email);
            DateTimeOffset? capturedAt = ci.Quota.MergedFor(entry.Email)?.Card.CapturedAt;
            candidates.Add(BurnCandidate.From(entry, limits, search.Now, rosterOrder: candidates.Count) with
            {
                HasStoredCiToken = await HasUsableTokenAsync(entry, search, cancellationToken),
                HasStoredApiKey = await HasUsableKeyAsync(entry, search, cancellationToken),
                RefreshFailure = refreshFailure,
                UsageCapturedAt = capturedAt,
            });
        }

        return ProactiveRotationPolicy.SelectCiTarget(new CiSelectionRequest(
            candidates,
            search.ActiveHolders,
            search.Now,
            policy.EffectiveFiveHourThresholdPercent,
            policy.EffectiveSevenDayThresholdPercent,
            AvoidLiveHolders: allowOverlapFallback || search.ConflictPolicy == ConflictPolicy.AvoidLiveHolders,
            AllowOverlapFallback: allowOverlapFallback,
            OverlapMaxUsedPercent: policy.OverlapMaxUsedPercent,
            Excluded: search.Excluded,
            BurnPolicy: CiSpareRules.From(policy).Burn,
            Needs: new CiSecretNeeds(CiToken: search.RequireToken, ApiKey: search.RequireKey),
            SourceWorstUsedPercent: sourceWorstUsedPercent));
    }

    public void ApplyOverlapCooldown(RotationContext context, List<ResolvedRoleTarget> targets, List<string> skipped)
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

    public List<ResolvedRoleTarget> ResolveTargetRoles(
        Roster roster,
        SmartRotateRequest request,
        CiAutomationOptions policy,
        DateTimeOffset now)
    {
        HashSet<CiRole>? exactRoles = request.TargetRoles is { Count: > 0 }
            ? [.. request.TargetRoles]
            : null;
        HashSet<string>? requestedPrefixes = request.RolePrefixes is { Count: > 0 }
            ? new HashSet<string>(request.RolePrefixes.Select(static p => p.Trim()), StringComparer.OrdinalIgnoreCase)
            : null;

        List<ResolvedRoleTarget> targets = [];
        Dictionary<CiRole, int> targetIndexByRole = [];
        foreach (RosterEntry entry in roster.Entries.Where(entry => request.SourceAccount is not AccountEmail source || entry.Email == source))
        {
            bool needsRotation = request.Force || request.SourceAccount is not null || IsPastLimit(entry, policy, now);
            foreach (CiRoleAssignment assignment in entry.CiRoles)
            {
                CiRole role = assignment.Role;
                if (!MatchesRoleRequest(role, exactRoles, requestedPrefixes, needsRotation))
                {
                    continue;
                }

                if (targetIndexByRole.TryGetValue(role, out int existingIndex))
                {
                    targets[existingIndex] = targets[existingIndex].MergedWith(entry, assignment);
                }
                else
                {
                    targetIndexByRole[role] = targets.Count;
                    targets.Add(new ResolvedRoleTarget(role, assignment, [entry]));
                }
            }
        }

        return targets;
    }

    public async Task<(HashSet<string> RunningOrgs, bool RateLimited, string? Error)> CheckAutoFailoverCostGatesAsync(
        IEnumerable<CiRole> keyRoles,
        CancellationToken cancellationToken)
    {
        ConfigurationSwitchDefinition costGate = ConfigurationSwitchCatalog.Default.CostGate;
        HashSet<string> runningOrgs = [with(StringComparer.OrdinalIgnoreCase)];
        List<string> orgs =
        [
            .. keyRoles
                .Where(static role => role.Scope == CiSecretScope.Organization)
                .Select(static role => role.Owner)
                .Distinct(StringComparer.OrdinalIgnoreCase),
        ];

        string? firstError = null;
        foreach (string org in orgs)
        {
            Result<string?, GhApiFailure> read = await ci.Reader.GetVariableAsync(
                GitHubScopeTarget.Organization(org),
                costGate.Name,
                cancellationToken);
            if (read.IsFailure)
            {
                if (read.Error.RateLimited)
                {
                    return (runningOrgs, true, read.Error.Message);
                }

                firstError ??= $"{org}: could not read {costGate.Name}: {read.Error.Message}";
                continue;
            }

            if (costGate.IsRunning(read.Value))
            {
                runningOrgs.Add(org);
            }
            else
            {
                firstError ??= $"{org}: {costGate.Name} is not true (fail-closed).";
            }
        }

        return (runningOrgs, false, firstError);
    }

    public async Task<RotationWriteOutcome> ExecuteWritesAsync(
        RotationContext context,
        RotationPlan plan,
        RotationDestination destination,
        CancellationToken cancellationToken)
    {
        List<((CiRole Role, bool IsKey) Item, SecretTarget Secret, string Value)> writes = [];
        List<string> skipped = [];
        int prepareFailures = 0;
        foreach (ResolvedRoleTarget target in plan.Targets)
        {
            Result<List<((CiRole Role, bool IsKey) Item, SecretTarget Secret, string Value)>, GhApiFailure> prepared =
                await PrepareRoleWritesAsync(context, plan, destination, target, cancellationToken);
            if (prepared is { IsSuccess: true, Value.Count: > 0 })
            {
                writes.AddRange(prepared.Value);
                continue;
            }

            skipped.Add(target.Role.Prefix);
            if (prepared.IsFailure)
            {
                prepareFailures++;
                if (prepared.Error.RateLimited)
                {
                    return new RotationWriteOutcome([], skipped, prepareFailures, RateLimited: true);
                }
            }
        }

        if (writes.Count == 0)
        {
            return new RotationWriteOutcome([], skipped, Math.Max(prepareFailures, skipped.Count), RateLimited: false);
        }

        SecretWriteBatch<(CiRole Role, bool IsKey)> batch = await SendWritesAsync(context, destination.Account.Email, writes);
        if (batch.Sent.Count > 0)
        {
            if (destination.UsedOverlapFallback)
            {
                DateTimeOffset until = ci.Clock.GetUtcNow().AddMinutes(runtimeConfig.LocalAutomation.CooldownMinutes);
                foreach (CiRole role in batch.Sent.Select(static sent => sent.Item.Role))
                {
                    _overlapCooldowns[role] = until;
                }
            }

            await RecordSentHalvesAsync(context, destination.Account, batch);
        }

        List<string> rotatedRoles = [.. batch.Sent.Select(static sent => sent.Item.Role.Prefix).Distinct(StringComparer.OrdinalIgnoreCase)];
        return new RotationWriteOutcome(rotatedRoles, skipped, batch.Failed.Count + prepareFailures, batch.RateLimited);
    }

    private async Task<bool> HasUsableTokenAsync(RosterEntry entry, CiAccountSearch search, CancellationToken cancellationToken)
    {
        bool recorded = entry.CiTokenStoredOn is not null;
        return recorded && search.RequireToken
            ? await IsStoredAsync(SecretKind.CiToken, entry.Email, cancellationToken)
            : recorded;
    }

    private async Task<bool> HasUsableKeyAsync(RosterEntry entry, CiAccountSearch search, CancellationToken cancellationToken)
    {
        bool recorded = entry.ConsoleApiKeySetOn is not null;
        if (!recorded || !search.RequireKey)
        {
            return recorded;
        }

        ExtraUsageState? extraUsage = ci.Quota.MergedFor(entry.Email)?.Merged.ExtraUsage;
        return ApiCreditPool.Evaluate(entry, extraUsage, hasStoredKey: true, search).Eligible
            && await IsStoredAsync(SecretKind.ConsoleApiKey, entry.Email, cancellationToken);
    }

    private async Task<bool> IsStoredAsync(SecretKind kind, AccountEmail email, CancellationToken cancellationToken)
    {
        Result<string?, string> read = await ci.Store.ReadAsync(kind, email, cancellationToken);
        return read.IsSuccess && !string.IsNullOrWhiteSpace(read.Value);
    }

    private bool IsPastLimit(RosterEntry entry, CiAutomationOptions policy, DateTimeOffset now) =>
        ApiCreditPool.IsExhausted(entry, now)
        || ProactiveRotationPolicy.EvaluateThreshold(
            ci.Quota.MergedLimitsFor(entry.Email),
            now,
            policy.EffectiveFiveHourThresholdPercent,
            policy.EffectiveSevenDayThresholdPercent) is not null;

    private async Task<Result<Unit, GhApiFailure>> ConfirmCostGateRunningAsync(string organization)
    {
        ConfigurationSwitchDefinition costGate = ConfigurationSwitchCatalog.Default.CostGate;
        Result<string?, GhApiFailure> read = await ci.Reader.GetVariableAsync(
            GitHubScopeTarget.Organization(organization),
            costGate.Name,
            CancellationToken.None);
        if (read.IsFailure)
        {
            return Result<Unit, GhApiFailure>.Failure(read.Error with
            {
                Message = read.Error.RateLimited
                    ? ICiSecretWriter.RateLimitMessage
                    : $"{costGate.Name} could not be read before key write.",
            });
        }

        return costGate.IsRunning(read.Value)
            ? Result<Unit, GhApiFailure>.Success(Unit.Value)
            : Result<Unit, GhApiFailure>.Failure(new GhApiFailure($"{costGate.Name} is no longer true (fail-closed).", RateLimited: false));
    }

    private async Task<Result<List<((CiRole Role, bool IsKey) Item, SecretTarget Secret, string Value)>, GhApiFailure>> PrepareRoleWritesAsync(
        RotationContext context,
        RotationPlan plan,
        RotationDestination destination,
        ResolvedRoleTarget target,
        CancellationToken cancellationToken)
    {
        CiRole role = target.Role;
        (CiTokenSecret? Secret, string? Value, bool IsKey)[] halves =
        [
            (role.TokenSecret, target.Assignment.HasToken ? destination.Token : null, false),
            (role.KeySecret, plan.KeyRoles.Contains(role) ? destination.Key : null, true),
        ];
        List<((CiRole Role, bool IsKey) Item, SecretTarget Secret, string Value)> writes = [];
        foreach ((CiTokenSecret? secret, string? value, bool isKey) in halves)
        {
            if (secret is null || value is null)
            {
                continue;
            }

            Result<SecretTarget, GhApiFailure> access = await ci.Reader.ReadAccessAsync(
                secret,
                cancellationToken,
                allowCreateOrgSecret: !context.IsAutoFailover);
            if (access.IsFailure)
            {
                return Result<List<((CiRole Role, bool IsKey) Item, SecretTarget Secret, string Value)>, GhApiFailure>.Failure(access.Error);
            }

            writes.Add(((role, isKey), access.Value, value));
        }

        return Result<List<((CiRole Role, bool IsKey) Item, SecretTarget Secret, string Value)>, GhApiFailure>.Success(writes);
    }

    private async Task<SecretWriteBatch<(CiRole Role, bool IsKey)>> SendWritesAsync(
        RotationContext context,
        AccountEmail account,
        List<((CiRole Role, bool IsKey) Item, SecretTarget Secret, string Value)> writes)
    {
        List<((CiRole Role, bool IsKey) Item, SecretTarget Secret, DateTimeOffset SetAt)> sent = [];
        List<string> failed = [];
        bool rateLimited = false;
        foreach (IGrouping<string?, ((CiRole Role, bool IsKey) Item, SecretTarget Secret, string Value)> group in writes
            .OrderBy(static write => write.Item.IsKey)
            .GroupBy(static write => write.Item.IsKey ? write.Item.Role.Owner : null, StringComparer.OrdinalIgnoreCase))
        {
            Func<Task<Result<Unit, GhApiFailure>>>? maySend = context.IsAutoFailover && group.Key is string organization
                ? () => ConfirmCostGateRunningAsync(organization)
                : null;
            SecretWriteBatch<(CiRole Role, bool IsKey)> batch = await SecretWrites.SendAsync(
                [.. group],
                ci.Writer,
                ci.Clock,
                onAnswered: (item, _, isSet) =>
                {
                    if (isSet)
                    {
                        signals.Telemetry.RecordCiRotation(context.Trigger, item.Role.Prefix);
                    }
                    else
                    {
                        LogSmartRotateWriteFailed(item.Role.Prefix, account.Value);
                    }
                },
                maySend: maySend);
            sent.AddRange(batch.Sent);
            failed.AddRange(batch.Failed);
            if (batch.RateLimited)
            {
                rateLimited = true;
                break;
            }
        }

        return new SecretWriteBatch<(CiRole Role, bool IsKey)>(sent, failed, rateLimited);
    }

    private async Task RecordSentHalvesAsync(RotationContext context, RosterEntry account, SecretWriteBatch<(CiRole Role, bool IsKey)> batch)
    {
        var today = DateOnly.FromDateTime(ci.Clock.GetLocalNow().DateTime);
        DateOnly tokenDay = account.CiTokenStoredOn ?? today;
        await ci.RosterFile.UpdateAsync(
            current =>
            {
                if (current.Find(account.Email) is not RosterEntry existing)
                {
                    return current;
                }

                RosterEntry updated = existing;
                foreach (((CiRole role, bool isKey), _, DateTimeOffset setAt) in batch.Sent)
                {
                    updated = isKey ? updated.ClaimingKey(role, today, setAt) : updated.ClaimingToken(role, tokenDay, setAt);
                }

                return current.With(updated);
            },
            CancellationToken.None,
            via: context.IsAutoFailover ? LaneVia.AutoRotate : LaneVia.Assign);

        ci.Marks.Start(batch.Sent.Where(static sent => sent.Item.IsKey).Select(static sent => sent.Item.Role.KeySecret).OfType<CiTokenSecret>().ToList(), batch.RateLimited);
    }

    private static bool MatchesRoleRequest(
        CiRole role,
        HashSet<CiRole>? exactRoles,
        HashSet<string>? requestedPrefixes,
        bool needsRotation)
    {
        if (exactRoles is not null)
        {
            return exactRoles.Contains(role);
        }

        if (requestedPrefixes is null)
        {
            return needsRotation;
        }

        return requestedPrefixes.Contains(role.Prefix)
            || requestedPrefixes.Contains(role.Name)
            || requestedPrefixes.Contains(role.TokenSecret.Name);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Smart rotate failed to write secret for role {Role} ({Account})")]
    private partial void LogSmartRotateWriteFailed(string role, string account);
}
