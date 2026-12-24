using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Accounts;

internal sealed partial class CiFailoverCoordinator
{
    public async Task<AccountEmail?> SelectNextCiAccountAsync(
        Roster roster,
        IReadOnlyList<FleetHolder> activeHolders,
        IReadOnlySet<AccountEmail>? excluded,
        bool requireKey,
        ConflictPolicy conflictPolicy,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        bool requireToken = true)
    {
        List<BurnCandidate> candidates = [];
        int order = 0;
        foreach (RosterEntry entry in roster.Entries)
        {
            IReadOnlyList<UsageLimit> limits = quota.MergedFor(entry.Email)?.Rows.Select(static row => row.Limit).ToList() ?? [];
            bool hasStoredToken = entry.CiTokenStoredOn is not null;
            if (requireToken && hasStoredToken)
            {
                Result<string?, string> tokenCheck = await secretStore.ReadAsync(SecretKind.CiToken, entry.Email, cancellationToken);
                hasStoredToken = tokenCheck.IsSuccess && !string.IsNullOrWhiteSpace(tokenCheck.Value);
            }

            bool hasStoredKey = entry.ConsoleApiKeySetOn is not null;
            if (requireKey && hasStoredKey)
            {
                Result<string?, string> keyCheck = await secretStore.ReadAsync(SecretKind.ConsoleApiKey, entry.Email, cancellationToken);
                hasStoredKey = keyCheck.IsSuccess && !string.IsNullOrWhiteSpace(keyCheck.Value);
                if (hasStoredKey)
                {
                    ExtraUsageState? extraUsage = quota.MergedFor(entry.Email)?.Merged.ExtraUsage;
                    hasStoredKey = ApiCreditPool.Evaluate(entry, extraUsage, hasStoredKey: true, now, activeHolders, conflictPolicy).Eligible;
                }
            }

            candidates.Add(new BurnCandidate(
                entry.Email,
                entry.Paused,
                limits,
                HasCredentials: true,
                IsLive: false,
                HeldElsewhere: false,
                CliLoggedOut: false,
                HasStoredCiToken: hasStoredToken,
                HasStoredApiKey: hasStoredKey,
                ApiCreditExhausted: ApiCreditPool.IsExhausted(entry, now),
                RosterOrder: order++));
        }

        BurnPolicy burnPolicy = new(BurnNowWindowHours: Policy.BurnNowWindowHours);
        return BurnOrderPlanner.SelectNextCiAccount(
            candidates,
            activeHolders,
            excluded,
            now,
            burnPolicy,
            conflictPolicy,
            requireStoredCiToken: requireToken,
            requireStoredApiKey: requireKey,
            excludeApiCreditExhausted: requireKey);
    }

    private List<ResolvedRoleTarget> ResolveTargetRoles(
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
        foreach (RosterEntry entry in roster.Entries)
        {
            if (!entry.CiRoles.Any())
            {
                continue;
            }

            if (request.SourceAccount is AccountEmail source && entry.Email != source)
            {
                continue;
            }

            double worstPercent = quota.MergedFor(entry.Email)?
                .Rows
                .Where(row => row.Limit.Kind is LimitKind.Session or LimitKind.WeeklyAll && !row.Limit.HasResetBy(now))
                .Select(static row => row.Limit.Percent)
                .DefaultIfEmpty(0.0)
                .Max() ?? 0.0;

            bool needsRotation = request.Force
                || request.SourceAccount is not null
                || worstPercent >= policy.RotateThresholdPercent
                || ApiCreditPool.IsExhausted(entry, now);

            foreach (CiRoleAssignment assignment in entry.CiRoles)
            {
                CiRole role = assignment.Role;
                if (!MatchesRoleRequest(role, exactRoles, requestedPrefixes, needsRotation))
                {
                    continue;
                }

                if (targetIndexByRole.TryGetValue(role, out int existingIndex))
                {
                    ResolvedRoleTarget existing = targets[existingIndex];
                    CiRoleAssignment merged = existing.Assignment with
                    {
                        TokenSetOn = existing.Assignment.TokenSetOn ?? assignment.TokenSetOn,
                        TokenSetAt = existing.Assignment.TokenSetAt ?? assignment.TokenSetAt,
                        KeySetOn = existing.Assignment.KeySetOn ?? assignment.KeySetOn,
                        KeySetAt = existing.Assignment.KeySetAt ?? assignment.KeySetAt,
                    };
                    List<RosterEntry> holders = existing.Holders.Any(h => h.Email == entry.Email)
                        ? [.. existing.Holders]
                        : [.. existing.Holders, entry];
                    targets[existingIndex] = existing with { Assignment = merged, Holders = holders };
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

    private async Task<(HashSet<string> RunningOrgs, bool RateLimited, string? Error)> CheckAutoFailoverCostGatesAsync(
        IReadOnlyList<ResolvedRoleTarget> targets,
        Func<CiRole, bool> catalogIsKeyed,
        CancellationToken cancellationToken)
    {
        ConfigurationSwitchDefinition costGate = ConfigurationSwitchCatalog.Default.CostGate;
        HashSet<string> runningOrgs = new(StringComparer.OrdinalIgnoreCase);
        List<string> orgs =
        [
            .. targets
                .Where(target => target.Assignment.HasKey && target.Role.Scope == CiSecretScope.Organization && catalogIsKeyed(target.Role) && target.Role.KeySecret is not null)
                .Select(static t => t.Role.Owner)
                .Distinct(StringComparer.OrdinalIgnoreCase),
        ];

        string? firstError = null;
        foreach (string org in orgs)
        {
            Result<string?, GhApiFailure> read = await reader.GetVariableAsync(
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

    private async Task<Result<Unit, string>> ConfirmCostGateRunningAsync(string organization)
    {
        ConfigurationSwitchDefinition costGate = ConfigurationSwitchCatalog.Default.CostGate;
        Result<string?, GhApiFailure> read = await reader.GetVariableAsync(
            GitHubScopeTarget.Organization(organization),
            costGate.Name,
            CancellationToken.None);
        if (read.IsFailure)
        {
            return Result<Unit, string>.Failure(read.Error.RateLimited
                ? GhSecretWriter.RateLimitMessage
                : $"{costGate.Name} could not be read before key write.");
        }

        return costGate.IsRunning(read.Value)
            ? Result<Unit, string>.Success(Unit.Value)
            : Result<Unit, string>.Failure($"{costGate.Name} is no longer true (fail-closed).");
    }

    private async Task<RotationWriteOutcome> ExecuteWritesAsync(
        IReadOnlyList<ResolvedRoleTarget> targets,
        RosterEntry targetEntry,
        string? tokenValue,
        string? keyValue,
        Func<ResolvedRoleTarget, bool> isKeyed,
        string trigger,
        bool recheckCostGateBeforeKeySend,
        CancellationToken cancellationToken)
    {
        List<(CiRole Role, bool IsKey, SecretTarget Secret, string Value)> tokenWrites = [];
        List<(CiRole Role, bool IsKey, SecretTarget Secret, string Value)> keyWrites = [];
        List<string> skipped = [];

        foreach (ResolvedRoleTarget target in targets)
        {
            CiRole role = target.Role;
            bool writeToken = tokenValue is not null && target.Assignment.HasToken;
            bool writeKey = keyValue is not null && isKeyed(target) && role.KeySecret is not null;
            if (!writeToken && !writeKey)
            {
                skipped.Add(role.Prefix);
                continue;
            }

            SecretTarget? tokenTarget = null;
            if (writeToken)
            {
                Result<SecretTarget, GhApiFailure> tokenAccess = await reader.ReadAccessAsync(
                    role.TokenSecret,
                    cancellationToken,
                    allowCreateOrgSecret: !recheckCostGateBeforeKeySend);
                if (tokenAccess.IsFailure)
                {
                    skipped.Add(role.Prefix);
                    if (tokenAccess.Error.RateLimited)
                    {
                        return new RotationWriteOutcome([], skipped, 1, RateLimited: true);
                    }

                    continue;
                }

                tokenTarget = tokenAccess.Value;
            }

            SecretTarget? keyTarget = null;
            if (writeKey)
            {
                Result<SecretTarget, GhApiFailure> keyAccess = await reader.ReadAccessAsync(
                    role.KeySecret!,
                    cancellationToken,
                    allowCreateOrgSecret: !recheckCostGateBeforeKeySend);
                if (keyAccess.IsFailure)
                {
                    skipped.Add(role.Prefix);
                    if (keyAccess.Error.RateLimited)
                    {
                        return new RotationWriteOutcome([], skipped, 1, RateLimited: true);
                    }

                    continue;
                }

                keyTarget = keyAccess.Value;
            }

            if (tokenTarget is not null)
            {
                tokenWrites.Add((role, false, tokenTarget, tokenValue!));
            }

            if (keyTarget is not null)
            {
                keyWrites.Add((role, true, keyTarget, keyValue!));
            }
        }

        if (tokenWrites.Count == 0 && keyWrites.Count == 0)
        {
            return new RotationWriteOutcome([], skipped, skipped.Count, RateLimited: false);
        }

        List<((CiRole Role, bool IsKey) Item, SecretTarget Secret, DateTimeOffset SetAt)> allSent = [];
        int totalFailed = 0;
        bool rateLimited = false;

        if (tokenWrites.Count > 0)
        {
            SecretWriteBatch<(CiRole Role, bool IsKey)> tokenBatch = await SecretWrites.SendAsync(
                [.. tokenWrites.Select(static w => ((w.Role, w.IsKey), w.Secret, w.Value))],
                secretWriter,
                clock,
                onSet: (item, _) => telemetry.RecordCiRotation(trigger, item.Role.Prefix),
                onFailed: (item, _) => LogSmartRotateWriteFailed(item.Role.Prefix, targetEntry.Email.Value));
            allSent.AddRange(tokenBatch.Sent);
            totalFailed += tokenBatch.Failed.Count;
            rateLimited |= tokenBatch.RateLimited;
        }

        if (!rateLimited && keyWrites.Count > 0)
        {
            foreach (IGrouping<string, (CiRole Role, bool IsKey, SecretTarget Secret, string Value)> group in
                keyWrites.GroupBy(static w => w.Role.Owner, StringComparer.OrdinalIgnoreCase))
            {
                if (rateLimited)
                {
                    break;
                }

                Func<Task<Result<Unit, string>>>? maySend = recheckCostGateBeforeKeySend
                    ? () => ConfirmCostGateRunningAsync(group.Key)
                    : null;
                SecretWriteBatch<(CiRole Role, bool IsKey)> keyBatch = await SecretWrites.SendAsync(
                    [.. group.Select(static w => ((w.Role, w.IsKey), w.Secret, w.Value))],
                    secretWriter,
                    clock,
                    onSet: (item, _) => telemetry.RecordCiRotation(trigger, item.Role.Prefix),
                    onFailed: (item, _) => LogSmartRotateWriteFailed(item.Role.Prefix, targetEntry.Email.Value),
                    maySend: maySend);
                allSent.AddRange(keyBatch.Sent);
                totalFailed += keyBatch.Failed.Count;
                rateLimited |= keyBatch.RateLimited;
            }
        }

        List<string> rotatedRoles = [];
        if (allSent.Count > 0)
        {
            var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
            DateOnly tokenDay = targetEntry.CiTokenStoredOn ?? today;
            await rosterFile.UpdateAsync(
                current =>
                {
                    if (current.Find(targetEntry.Email) is not RosterEntry existing)
                    {
                        return current;
                    }

                    RosterEntry updated = existing;
                    foreach (((CiRole role, bool isKey), _, DateTimeOffset setAt) in allSent)
                    {
                        updated = isKey ? updated.ClaimingKey(role, today, setAt) : updated.ClaimingToken(role, tokenDay, setAt);
                    }

                    return current.With(updated);
                },
                CancellationToken.None,
                via: string.Equals(trigger, "auto_failover", StringComparison.Ordinal) ? LaneVia.AutoRotate : LaneVia.Assign);

            rotatedRoles = [.. allSent.Select(static s => s.Item.Role.Prefix).Distinct(StringComparer.OrdinalIgnoreCase)];
            List<CiTokenSecret> keysSet = [.. allSent.Where(static s => s.Item.IsKey && s.Item.Role.KeySecret is not null).Select(static s => s.Item.Role.KeySecret!)];
            marks.Start(keysSet, rateLimited);
        }

        return new RotationWriteOutcome(rotatedRoles, skipped, totalFailed, rateLimited);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Smart rotate failed to write secret for role {Role} ({Account})")]
    private partial void LogSmartRotateWriteFailed(string role, string account);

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

    private sealed record ResolvedRoleTarget(
        CiRole Role,
        CiRoleAssignment Assignment,
        IReadOnlyList<RosterEntry> Holders);

    private sealed record RotationWriteOutcome(
        IReadOnlyList<string> RotatedRoles,
        IReadOnlyList<string> SkippedRoles,
        int Failed,
        bool RateLimited);
}
