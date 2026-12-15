using System.Globalization;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Accounts;

/// <summary>Outcome of one API key auto-rotation pass.</summary>
internal sealed record ApiKeyAutoRotationPassResult(
    bool Skipped,
    bool RateLimited,
    int AccountsCleared,
    int AccountsExhausted,
    int RolesRotated,
    int OrganizationsDisabled,
    int OrganizationsReenabled,
    string Summary,
    string? Error);

/// <summary>
/// Single-pass coordinator for unattended CI Console API key rotation:
/// clears accounts whose monthly reset window has passed, detects non-fork
/// <c>key-credit-stop-*</c> artifacts across configured lane repositories,
/// rotates exhausted accounts' keyed roles to the next eligible zero-billing
/// spare, disables <c>CLAUDE_API_KEYS_DISABLED</c> when zero eligible spares
/// remain, and re-enables it once a reset account becomes eligible again.
/// </summary>
internal sealed partial class ApiKeyAutoRotationCoordinator(
    ClaudeCodeAccountRotationConfiguration configuration,
    RosterFile rosterFile,
    QuotaState quota,
    LaneCatalogStore laneCatalog,
    ISecretStore secretStore,
    IGhApiReader reader,
    ICiSecretWriter secretWriter,
    IGhVariableWriter variableWriter,
    AssignJobs assignJobs,
    KeyCreditMarks marks,
    ApiKeyAutoRotationStateFile stateFile,
    IDesktopNotifier notifier,
    TimeProvider clock,
    ILogger<ApiKeyAutoRotationCoordinator> logger) : IDisposable
{
    private const string SwitchChanged = "an API key switch was changed during this check.";
    private const int UnreadStopPassesBeforeNotifying = 2;

    private static readonly string _switchesOff =
        $"set {ApiKeySwitchBridge.CostGate.Name} to false and {string.Join(", ", ApiKeySwitchBridge.CostGate.InvertedLegacyAliases)} to true, in lowercase, where they exist.";

    private readonly SemaphoreSlim _passGate = new(1, 1);

    public bool IsEnabled => configuration.ApiKeyAutoRotation?.Enabled == true;

    public TimeSpan PollInterval => TimeSpan.FromMinutes(
        configuration.ApiKeyAutoRotation?.PollIntervalMinutes ?? ApiKeyAutoRotationConfiguration.DefaultPollIntervalMinutes);

    public bool InProgress => _passGate.CurrentCount == 0;

    public ApiKeyAutoRotationSnapshot State => stateFile.Snapshot;

    public async Task<ApiKeyAutoRotationPassResult> RunPassAsync(CancellationToken cancellationToken)
    {
        if (!await _passGate.WaitAsync(0, cancellationToken))
        {
            return new ApiKeyAutoRotationPassResult(
                Skipped: true,
                RateLimited: false,
                0,
                0,
                0,
                0,
                0,
                "An API key credit check is already running.",
                Error: null);
        }

        try
        {
            return await ExecutePassAsync(cancellationToken);
        }
        finally
        {
            _passGate.Release();
        }
    }

    public void Dispose() => _passGate.Dispose();

    private async Task<ApiKeyAutoRotationPassResult> ExecutePassAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = clock.GetUtcNow();
        int accountsCleared = await ClearResetAccountsAsync(now, cancellationToken);

        Result<Func<CiRole, bool>, string> keyedRead = await laneCatalog.KeyedForWriteAsync(cancellationToken);
        if (keyedRead.IsFailure)
        {
            LogCatalogUnavailable(logger, keyedRead.Error);
            await RecordOutcomeAsync(now, "Skipped: lane catalog unreadable.", keyedRead.Error);
            return new ApiKeyAutoRotationPassResult(false, false, accountsCleared, 0, 0, 0, 0, "Skipped: lane catalog unreadable.", keyedRead.Error);
        }

        Func<CiRole, bool> isKeyed = keyedRead.Value;
        Roster roster = await rosterFile.ReadAsync(cancellationToken);
        Dictionary<string, List<CiRole>> rolesByOrg = KeyedRolesByOrganization(roster, isKeyed);
        if (rolesByOrg.Count == 0)
        {
            string emptySummary = accountsCleared > 0
                ? $"Cleared {accountsCleared} reset account(s); no keyed organization roles configured."
                : "No keyed organization roles to check.";
            await RecordOutcomeAsync(now, emptySummary, error: null);
            return new ApiKeyAutoRotationPassResult(false, false, accountsCleared, 0, 0, 0, 0, emptySummary, Error: null);
        }

        int accountsExhausted = 0;
        int rolesRotated = 0;
        int orgsDisabled = 0;
        int orgsReenabled = 0;
        bool rateLimited = false;
        List<string> notes = [];
        List<string> errors = [];
        HashSet<string> unreadStops = new(StringComparer.OrdinalIgnoreCase);

        foreach ((string organization, List<CiRole> orgRoles) in rolesByOrg.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            ApiKeySwitchRead switchRead = await ApiKeySwitchBridge.ReadAsync(reader, organization, errors, cancellationToken);
            if (!switchRead.Known)
            {
                if (switchRead.RateLimited)
                {
                    rateLimited = true;
                    break;
                }

                if (stateFile.Snapshot.UnreadStopPassesFor(organization) > 0)
                {
                    unreadStops.Add(organization);
                    await CountUnreadStopAsync(organization);
                }

                continue;
            }

            bool apiKeysDisabled = switchRead.Disabled;
            if ((!apiKeysDisabled || switchRead.Unexpected) && stateFile.Snapshot.IsAutoDisabled(organization))
            {
                if (switchRead.Unexpected)
                {
                    notes.Add($"Gave up the record of an earlier disable in {organization}: an API key switch holds an unexpected value. Correct the value. The tool will not turn API keys back on; once credit is available, do it by hand.");
                }

                _ = await TrySetAutoDisabledAsync(organization, disabled: false, [], errors);
            }

            if (!switchRead.Unexpected && stateFile.Snapshot.IsUnexpectedValueNotified(organization))
            {
                await TryUpdateMarksAsync(snapshot => snapshot.WithUnexpectedValueNotified(organization, notified: false));
            }

            if (switchRead.AllUnset)
            {
                if (stateFile.Snapshot.IsAutoDisabled(organization))
                {
                    _ = await TrySetAutoDisabledAsync(organization, disabled: false, [], errors);
                }

                notes.Add($"Skipped API key rotation in {organization}: {ApiKeySwitchBridge.CostGate.Name} is unset (fail-closed) and no legacy alias is set.");
                LogCostGateUnset(logger, organization, ApiKeySwitchBridge.CostGate.Name);
                continue;
            }

            if (!apiKeysDisabled)
            {
                (int detected, bool detectRateLimited) = await DetectCreditStopsAsync(organization, isKeyed, now, errors, cancellationToken);
                accountsExhausted += detected;
                if (detectRateLimited)
                {
                    rateLimited = true;
                    break;
                }

                roster = await rosterFile.ReadAsync(cancellationToken);
                List<CiRole> exhaustedRoles = [.. orgRoles.Where(role => KeyHolder(roster, role) is RosterEntry holder && ApiCreditPool.IsExhausted(holder, now))];
                if (exhaustedRoles.Count == 0)
                {
                    continue;
                }

                (RosterEntry Account, string ApiKey)? spare = await SelectTopSpareAsync(roster, isKeyed, now, cancellationToken);
                if (switchRead.Unexpected && spare is not null)
                {
                    notes.Add($"Did not rotate {exhaustedRoles.Count} exhausted role(s) in {organization}: an API key switch holds an unexpected value.");
                    await NotifyUnexpectedValueOnceAsync(organization, "exhausted keys were not rotated. Set each API key switch to lowercase true or false.");
                }
                else if (spare is (RosterEntry nextAccount, string nextKey))
                {
                    (int sent, bool writeRateLimited) = await RotateRolesAsync(organization, exhaustedRoles, nextAccount, nextKey, stampSynchronously: false, () => StillAsReadAsync(organization, switchRead, ownsDisable: false, [], errors), errors, cancellationToken);
                    rolesRotated += sent;
                    if (sent > 0)
                    {
                        string note = $"Rotated {sent} keyed role(s) in {organization} to {nextAccount.Email.Value}.";
                        notes.Add(note);
                        LogRotated(logger, sent, organization, nextAccount.Email.Value);
                        await NotifyBestEffortAsync("API key rotated", note);
                    }

                    if (writeRateLimited)
                    {
                        rateLimited = true;
                        break;
                    }
                }
                else
                {
                    bool anyUnexhaustedHolder = orgRoles.Any(role => KeyHolder(roster, role) is RosterEntry holder && !ApiCreditPool.IsExhausted(holder, now));
                    if (!anyUnexhaustedHolder)
                    {
                        ApiKeySwitchDiscovery discovery = await ApiKeySwitchBridge.DiscoverExistingTargetsAsync(
                            reader,
                            organization,
                            disable: true,
                            allowedNames: null,
                            errors,
                            cancellationToken);
                        if (discovery.RateLimited)
                        {
                            rateLimited = true;
                            break;
                        }

                        if (discovery.CanonicalUnread)
                        {
                            notes.Add($"Did not disable API keys in {organization}: the API key switches could not be read. The next check tries again.");
                            unreadStops.Add(organization);
                            await CountUnreadStopAsync(organization);
                            continue;
                        }

                        bool mayTurnBackOnLater = !switchRead.Unexpected;
                        if (mayTurnBackOnLater && await StillAsReadAsync(organization, switchRead, ownsDisable: false, [], errors) is { IsFailure: true } changed)
                        {
                            if (changed.Error == GhSecretWriter.RateLimitMessage)
                            {
                                rateLimited = true;
                                break;
                            }

                            mayTurnBackOnLater = false;
                        }

                        if (discovery.Targets.Count > 0 && mayTurnBackOnLater)
                        {
                            bool persistedIntent = await TrySetAutoDisabledAsync(
                                organization,
                                disabled: true,
                                [.. discovery.Targets.Select(static target => target.Name)],
                                errors);
                            if (!persistedIntent)
                            {
                                _ = await TrySetAutoDisabledAsync(organization, disabled: false, [], errors: []);
                                continue;
                            }
                        }

                        ApiKeySwitchWrite switchWrite = await ApiKeySwitchBridge.WriteTargetsAsync(variableWriter, organization, disable: true, discovery, errors, aliasesNeedCanonical: !mayTurnBackOnLater);
                        if (switchWrite.Toggled)
                        {
                            orgsDisabled++;
                            string note = $"All eligible promo API keys exhausted; set {switchWrite.UpdatedText} in {organization}."
                                + (mayTurnBackOnLater ? string.Empty : " The tool will not turn API keys back on. Once credit is available, do it by hand.");
                            notes.Add(note);
                            LogDisabledAllExhausted(logger, organization, switchWrite.UpdatedText);
                            await NotifyBestEffortAsync("API keys disabled", note);
                        }
                        else if (!switchWrite.KeepOwnership)
                        {
                            _ = await TrySetAutoDisabledAsync(organization, disabled: false, [], errors);
                        }

                        if (!mayTurnBackOnLater && !switchWrite.Toggled && switchWrite.WrittenNames.Count > 0)
                        {
                            await NotifyUnexpectedValueOnceAsync(organization, $"only part of the disable was written ({switchWrite.UpdatedText}). To finish it, {_switchesOff}");
                        }

                        if (switchWrite.RateLimited)
                        {
                            rateLimited = true;
                            break;
                        }
                    }
                    else
                    {
                        string note = $"No eligible spare API key available in {organization}; {exhaustedRoles.Count} role(s) remain exhausted while other role(s) still hold credit.";
                        notes.Add(note);
                    }
                }
            }
            else if (!switchRead.Unexpected && stateFile.Snapshot.IsAutoDisabled(organization))
            {
                roster = await rosterFile.ReadAsync(cancellationToken);
                (RosterEntry Account, string ApiKey)? spare = await SelectTopSpareAsync(roster, isKeyed, now, cancellationToken);
                if (spare is not (RosterEntry freshAccount, string freshKey))
                {
                    if (switchRead.HasActiveTargets)
                    {
                        IReadOnlyCollection<string> retryManaged = stateFile.Snapshot.ManagedVariablesFor(organization);
                        IReadOnlyCollection<string> candidateRetryNames = retryManaged.Count > 0
                            ? retryManaged
                            : [.. ApiKeySwitchBridge.CostGate.InvertedLegacyAliases];
                        List<string> retryNames = [.. candidateRetryNames.Where(switchRead.ActiveVariables.Contains)];
                        if (retryNames.Count > 0)
                        {
                            ApiKeySwitchDiscovery retryDiscovery = await ApiKeySwitchBridge.DiscoverExistingTargetsAsync(
                                reader,
                                organization,
                                disable: true,
                                retryNames,
                                errors,
                                cancellationToken);
                            if (retryDiscovery.RateLimited)
                            {
                                rateLimited = true;
                                break;
                            }

                            if (retryDiscovery.CanonicalUnread && retryNames.Contains(ApiKeySwitchBridge.CostGate.Name))
                            {
                                notes.Add($"Did not finish disabling API keys in {organization}: the API key switches could not be read. The next check tries again.");
                                unreadStops.Add(organization);
                                await CountUnreadStopAsync(organization);
                                continue;
                            }

                            if (retryDiscovery.Targets.Count > 0 && retryManaged.Count == 0)
                            {
                                if (await StillAsReadAsync(organization, switchRead, ownsDisable: true, [], errors) is { IsFailure: true } changed)
                                {
                                    if (changed.Error == GhSecretWriter.RateLimitMessage)
                                    {
                                        rateLimited = true;
                                        break;
                                    }

                                    continue;
                                }

                                bool persistedIntent = await TrySetAutoDisabledAsync(
                                    organization,
                                    disabled: true,
                                    [.. retryDiscovery.Targets.Select(static target => target.Name)],
                                    errors);
                                if (!persistedIntent)
                                {
                                    continue;
                                }
                            }

                            ApiKeySwitchWrite reconcileWrite = await ApiKeySwitchBridge.WriteTargetsAsync(variableWriter, organization, disable: true, retryDiscovery, errors);
                            if (reconcileWrite.Toggled)
                            {
                                orgsDisabled++;
                                notes.Add($"Finished disabling {reconcileWrite.UpdatedText} in {organization}.");
                                LogDisabledAllExhausted(logger, organization, reconcileWrite.UpdatedText);
                            }

                            if (reconcileWrite.RateLimited)
                            {
                                rateLimited = true;
                                break;
                            }
                        }
                    }

                    continue;
                }

                IReadOnlyCollection<string> recorded = stateFile.Snapshot.ManagedVariablesFor(organization);
                if (recorded.Contains(ApiKeySwitchBridge.CostGate.Name)
                    && ApiKeySwitchBridge.CostGate.InvertedLegacyAliases.FirstOrDefault(alias => !recorded.Contains(alias) && !ApiKeySwitchBridge.CostGate.IsRunningInverted(switchRead.Values![alias])) is string stoppingAlias)
                {
                    notes.Add($"Kept API keys off in {organization}: {stoppingAlias} is true, and the tool did not set it.");
                    continue;
                }

                List<CiRole> rolesToPush = [.. orgRoles.Where(role => KeyHolder(roster, role)?.Email != freshAccount.Email)];
                bool readyToReenable = true;
                if (rolesToPush.Count > 0)
                {
                    (int sent, bool writeRateLimited) = await RotateRolesAsync(organization, rolesToPush, freshAccount, freshKey, stampSynchronously: true, () => StillAsReadAsync(organization, switchRead, ownsDisable: true, [], errors), errors, cancellationToken);
                    rolesRotated += sent;
                    readyToReenable = !writeRateLimited && sent == rolesToPush.Count;
                    if (writeRateLimited)
                    {
                        rateLimited = true;
                        break;
                    }
                }
                else
                {
                    bool markRateLimited = await KeyCreditReset.MarkAsync([organization], reader, variableWriter, clock, logger);
                    if (markRateLimited)
                    {
                        rateLimited = true;
                        break;
                    }
                }

                if (readyToReenable)
                {
                    IReadOnlyCollection<string> managed = stateFile.Snapshot.ManagedVariablesFor(organization);
                    IReadOnlyCollection<string> allowedReenable = managed.Count > 0
                        ? managed
                        : [.. ApiKeySwitchBridge.CostGate.InvertedLegacyAliases];
                    ApiKeySwitchDiscovery reenableDiscovery = await ApiKeySwitchBridge.DiscoverExistingTargetsAsync(
                        reader,
                        organization,
                        disable: false,
                        allowedReenable,
                        errors,
                        cancellationToken);
                    ApiKeySwitchWrite switchWrite = await ApiKeySwitchBridge.WriteTargetsAsync(variableWriter, organization, disable: false, reenableDiscovery, errors, mayWrite: (next, written) => StillAsReadAsync(organization, switchRead, ownsDisable: true, written, errors, next));
                    if (switchWrite.Toggled)
                    {
                        orgsReenabled++;
                        _ = await TrySetAutoDisabledAsync(organization, disabled: false, [], errors);
                        string note = $"Promo API credit available on {freshAccount.Email.Value}; set {switchWrite.UpdatedText} in {organization}.";
                        notes.Add(note);
                        LogReenabled(logger, organization, freshAccount.Email.Value, switchWrite.UpdatedText);
                        await NotifyBestEffortAsync("API keys re-enabled", note);
                    }
                    else if (switchWrite.WrittenNames.Count > 0 && switchWrite.Refusal == SwitchChanged)
                    {
                        _ = await TrySetAutoDisabledAsync(organization, disabled: false, [], errors);
                        notes.Add($"Stopped turning API keys back on in {organization} after {switchWrite.UpdatedText} was written: an API key switch was changed. The tool will not turn API keys back on. Once credit is available, do it by hand.");
                    }
                    else if (switchWrite.WrittenNames.Count > 0)
                    {
                        await TryClearManagedVariablesAsync(organization, switchWrite.WrittenNames, errors);
                    }

                    if (switchWrite.RateLimited)
                    {
                        rateLimited = true;
                        break;
                    }
                }
            }
        }

        if (!rateLimited)
        {
            await ForgetUnreadStopsAsync(rolesByOrg.Keys.Except(unreadStops));
        }

        string summary = BuildSummary(accountsCleared, accountsExhausted, rolesRotated, orgsDisabled, orgsReenabled, rateLimited, notes);
        string? error = errors.Count == 0 ? null : string.Join(" ", errors);
        await RecordOutcomeAsync(now, summary, error);
        return new ApiKeyAutoRotationPassResult(false, rateLimited, accountsCleared, accountsExhausted, rolesRotated, orgsDisabled, orgsReenabled, summary, error);
    }

    private async Task<int> ClearResetAccountsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        List<AccountEmail> cleared = [];
        await rosterFile.UpdateAsync(
            roster =>
            {
                cleared.Clear();
                Roster current = roster;
                foreach (RosterEntry entry in roster.Entries)
                {
                    if (ApiCreditPool.HasReset(entry, now))
                    {
                        cleared.Add(entry.Email);
                        current = current.With(entry with { ApiCreditExhaustedAt = null });
                    }
                }

                return cleared.Count == 0 ? roster : current;
            },
            cancellationToken,
            via: LaneVia.AutoRotate);

        foreach (AccountEmail email in cleared)
        {
            LogCreditResetCleared(logger, email.Value);
        }

        return cleared.Count;
    }

    private Dictionary<string, List<CiRole>> KeyedRolesByOrganization(Roster roster, Func<CiRole, bool> isKeyed)
    {
        HashSet<CiRole> roles = [];
        foreach (CiRoleAssignment assignment in roster.Entries.SelectMany(static entry => entry.CiRoles))
        {
            if (assignment.Role.Scope == CiSecretScope.Organization && isKeyed(assignment.Role) && assignment.Role.KeySecretName is not null)
            {
                roles.Add(assignment.Role);
            }
        }

        if (laneCatalog.Snapshot.Catalog is LaneCatalog catalog)
        {
            foreach (LaneCatalogRole catalogRole in catalog.Roles)
            {
                CiRole role = new(catalogRole.Prefix, CiSecretScope.Organization, catalog.Organization);
                if (isKeyed(role) && role.KeySecretName is not null)
                {
                    roles.Add(role);
                }
            }
        }

        Dictionary<string, List<CiRole>> byOrg = new(StringComparer.OrdinalIgnoreCase);
        foreach (CiRole role in roles)
        {
            if (!byOrg.TryGetValue(role.Owner, out List<CiRole>? list))
            {
                list = [];
                byOrg[role.Owner] = list;
            }

            list.Add(role);
        }

        foreach (List<CiRole> list in byOrg.Values)
        {
            list.Sort(static (left, right) => string.Compare(left.Prefix, right.Prefix, StringComparison.OrdinalIgnoreCase));
        }

        return byOrg;
    }

    private async Task<(int Detected, bool RateLimited)> DetectCreditStopsAsync(
        string organization,
        Func<CiRole, bool> isKeyed,
        DateTimeOffset now,
        List<string> errors,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> repositories = configuration.LaneRepositories ?? [];
        if (repositories.Count == 0)
        {
            return (0, false);
        }

        Roster roster = await rosterFile.ReadAsync(cancellationToken);
        int detected = 0;

        foreach (RosterEntry entry in roster.Entries)
        {
            if (ApiCreditPool.IsExhausted(entry, now))
            {
                continue;
            }

            List<CiRoleAssignment> heldKeyed =
            [
                .. entry.CiRoles.Where(assignment =>
                    assignment.HasKey
                    && assignment.Role.Scope == CiSecretScope.Organization
                    && string.Equals(assignment.Role.Owner, organization, StringComparison.OrdinalIgnoreCase)
                    && isKeyed(assignment.Role)
                    && assignment.Role.KeySecretName is not null),
            ];
            if (heldKeyed.Count == 0)
            {
                continue;
            }

            DateTimeOffset? hitAt = null;
            string? hitSecret = null;
            foreach (CiRoleAssignment assignment in heldKeyed)
            {
                DateTimeOffset cutoff = KeySetCutoff(assignment);
                foreach (string repository in repositories)
                {
                    Result<IReadOnlyList<CreditStopArtifact>, GhApiFailure> artifacts =
                        await reader.ListRepositoryCreditStopArtifactsAsync(repository, assignment.Role.KeySecretName!, cancellationToken);
                    if (artifacts.IsFailure)
                    {
                        errors.Add($"{repository} ({assignment.Role.KeySecretName}): {artifacts.Error.Message}");
                        if (artifacts.Error.RateLimited)
                        {
                            return (detected, true);
                        }

                        continue;
                    }

                    CreditStopArtifact? newest = artifacts.Value.LastOrDefault(artifact => artifact.CreatedAt > cutoff);
                    if (newest is not null)
                    {
                        hitAt = newest.CreatedAt;
                        hitSecret = assignment.Role.KeySecretName;
                        break;
                    }
                }

                if (hitAt is not null)
                {
                    break;
                }
            }

            if (hitAt is DateTimeOffset exhaustedAt)
            {
                await rosterFile.UpdateAsync(
                    current => current.Find(entry.Email) is RosterEntry existing
                        ? current.With(existing with { ApiCreditExhaustedAt = exhaustedAt })
                        : current,
                    CancellationToken.None,
                    via: LaneVia.AutoRotate);
                detected++;
                LogCreditStopDetected(logger, entry.Email.Value, hitSecret ?? string.Empty, exhaustedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            }
        }

        return (detected, false);
    }

    private async Task<(RosterEntry Account, string ApiKey)?> SelectTopSpareAsync(
        Roster roster,
        Func<CiRole, bool> isKeyed,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        Dictionary<AccountEmail, string> storedKeys = [];
        foreach (RosterEntry entry in roster.Entries)
        {
            ExtraUsageState? extraUsage = quota.MergedFor(entry.Email)?.Merged.ExtraUsage;
            if (!ApiCreditPool.Evaluate(entry, extraUsage, hasStoredKey: true, now).Eligible)
            {
                continue;
            }

            Result<string?, string> read = await secretStore.ReadAsync(SecretKind.ConsoleApiKey, entry.Email, cancellationToken);
            if (read.IsSuccess && !string.IsNullOrWhiteSpace(read.Value))
            {
                storedKeys[entry.Email] = read.Value;
            }
        }

        IReadOnlyList<RosterEntry> ranked = ApiCreditPool.RankEligible(
            roster,
            email => quota.MergedFor(email)?.Merged.ExtraUsage,
            storedKeys.ContainsKey,
            isKeyed,
            now);

        if (ranked.Count == 0)
        {
            return null;
        }

        RosterEntry chosen = ranked[0];
        return (chosen, storedKeys[chosen.Email]);
    }

    private async Task<(int Sent, bool RateLimited)> RotateRolesAsync(
        string organization,
        IReadOnlyList<CiRole> roles,
        RosterEntry targetAccount,
        string apiKey,
        bool stampSynchronously,
        Func<Task<Result<Unit, string>>> maySend,
        List<string> errors,
        CancellationToken cancellationToken)
    {
        Result<(int Sent, bool RateLimited), AssignRefusal> held = await assignJobs.HoldingAllAsync(roles, async () =>
        {
            List<(CiRole Role, SecretTarget Secret, string Value)> writes = [];
            foreach (CiRole role in roles)
            {
                if (role.KeySecret is not CiTokenSecret keySecret)
                {
                    continue;
                }

                Result<SecretTarget, GhApiFailure> access = await reader.ReadAccessAsync(keySecret, cancellationToken);
                if (access.IsFailure)
                {
                    errors.Add($"{keySecret}: {access.Error.Message}");
                    if (access.Error.RateLimited)
                    {
                        return (0, true);
                    }

                    continue;
                }

                writes.Add((role, access.Value, apiKey));
            }

            if (writes.Count == 0)
            {
                return (0, false);
            }

            SecretWriteBatch<CiRole> batch = await SecretWrites.SendAsync(
                writes,
                secretWriter,
                clock,
                onSet: static (_, _) => { },
                onFailed: static (_, _) => { },
                maySend);

            foreach (string failure in batch.Failed)
            {
                errors.Add(failure);
            }

            if (batch.Sent.Count > 0)
            {
                var setOn = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
                await rosterFile.UpdateAsync(
                    current =>
                    {
                        if (current.Find(targetAccount.Email) is not RosterEntry existing)
                        {
                            return current;
                        }

                        RosterEntry updated = existing;
                        foreach ((CiRole role, _, DateTimeOffset setAt) in batch.Sent)
                        {
                            updated = updated.ClaimingKey(role, setOn, setAt);
                        }

                        return current.With(updated);
                    },
                    CancellationToken.None,
                    via: LaneVia.AutoRotate);

                bool markRateLimited = false;
                if (stampSynchronously)
                {
                    if (!batch.RateLimited)
                    {
                        markRateLimited = await KeyCreditReset.MarkAsync([organization], reader, variableWriter, clock, logger);
                    }
                }
                else
                {
                    marks.Start(batch.Sent.Select(static item => item.Secret.Secret), batch.RateLimited);
                }

                return (batch.Sent.Count, batch.RateLimited || markRateLimited);
            }

            return (batch.Sent.Count, batch.RateLimited);
        });

        if (held.IsFailure)
        {
            errors.Add(held.Error.Message);
            return (0, false);
        }

        return held.Value;
    }

    /// <summary>
    /// Reads the switches and the tool's own record again and fails when either no
    /// longer is what the pass decided on, apart from what it has
    /// <paramref name="written"/> since. Asked before each step that pushes a key,
    /// turns keys on, or records a disable as the tool's own, so a change made
    /// during the pass wins. Also fails when <paramref name="turningOn"/> is the
    /// canonical switch while an alias still stops keys.
    /// </summary>
    private async Task<Result<Unit, string>> StillAsReadAsync(
        string organization,
        ApiKeySwitchRead read,
        bool ownsDisable,
        IReadOnlyList<ApiKeySwitchTarget> written,
        List<string> errors,
        ApiKeySwitchTarget? turningOn = null)
    {
        ApiKeySwitchRead now = await ApiKeySwitchBridge.ReadAsync(reader, organization, errors, CancellationToken.None);
        if (!now.Known)
        {
            return Result<Unit, string>.Failure(now.RateLimited ? GhSecretWriter.RateLimitMessage : "the API key switches could not be read again.");
        }

        Dictionary<string, string?> expected = new(read.Values!, StringComparer.Ordinal);
        foreach (ApiKeySwitchTarget target in written)
        {
            expected[target.Name] = GhVariableWriter.Flag(target.Value);
        }

        if (stateFile.Snapshot.IsAutoDisabled(organization) != ownsDisable || now.Values!.Any(pair => expected[pair.Key] != pair.Value))
        {
            return Result<Unit, string>.Failure(SwitchChanged);
        }

        string? stillStopping = turningOn?.Name == ApiKeySwitchBridge.CostGate.Name
            ? ApiKeySwitchBridge.CostGate.InvertedLegacyAliases.FirstOrDefault(alias => !ApiKeySwitchBridge.CostGate.IsRunningInverted(now.Values![alias]))
            : null;
        return stillStopping is null
            ? Result<Unit, string>.Success(Unit.Value)
            : Result<Unit, string>.Failure($"{stillStopping} is still true.");
    }

    private async Task TryClearManagedVariablesAsync(
        string organization,
        IReadOnlyCollection<string> writtenNames,
        List<string> errors)
    {
        try
        {
            await stateFile.UpdateAsync(
                snapshot => snapshot.WithoutManagedVariables(organization, writtenNames, clearOrganizationWhenEmpty: false),
                CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogStateWriteFailed(logger, exception.GetType().Name);
            errors.Add($"{organization}: could not persist partial re-enable state ({exception.GetType().Name}).");
        }
    }

    private async Task<bool> TrySetAutoDisabledAsync(
        string organization,
        bool disabled,
        IReadOnlyCollection<string> variables,
        List<string> errors)
    {
        try
        {
            await stateFile.UpdateAsync(
                snapshot => disabled
                    ? snapshot.WithAutoDisabled(organization, variables)
                    : snapshot.WithoutAutoDisabled(organization),
                CancellationToken.None);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogStateWriteFailed(logger, exception.GetType().Name);
            errors.Add($"{organization}: could not persist auto-rotation state ({exception.GetType().Name}); {ApiKeySwitchBridge.CostGate.Name} was not changed.");
            return false;
        }
    }

    /// <summary>One notification per organization until its switches hold normal values again, also across a restart.</summary>
    private async Task NotifyUnexpectedValueOnceAsync(string organization, string message)
    {
        if (stateFile.Snapshot.IsUnexpectedValueNotified(organization))
        {
            return;
        }

        await TryUpdateMarksAsync(snapshot => snapshot.WithUnexpectedValueNotified(organization, notified: true));
        await NotifyBestEffortAsync("API key switch needs fixing", $"{organization}: {message}");
    }

    /// <summary>One notification per organization, on the second pass in a row that could not read the switches for a disable.</summary>
    private async Task CountUnreadStopAsync(string organization)
    {
        int passes = stateFile.Snapshot.UnreadStopPassesFor(organization) + 1;
        if (passes > UnreadStopPassesBeforeNotifying)
        {
            return;
        }

        await TryUpdateMarksAsync(snapshot => snapshot.WithUnreadStopPasses(organization, passes));
        if (passes == UnreadStopPassesBeforeNotifying)
        {
            await NotifyBestEffortAsync("API keys not disabled", $"{organization}: no credit was left, but the API key switches could not be read in two checks in a row, so the disable is not done. The tool keeps trying. If there is still no credit, {_switchesOff}");
        }
    }

    private async Task ForgetUnreadStopsAsync(IEnumerable<string> organizations)
    {
        foreach (string organization in organizations.Where(name => stateFile.Snapshot.UnreadStopPassesFor(name) > 0))
        {
            await TryUpdateMarksAsync(snapshot => snapshot.WithUnreadStopPasses(organization, passes: 0));
        }
    }

    private async Task TryUpdateMarksAsync(Func<ApiKeyAutoRotationSnapshot, ApiKeyAutoRotationSnapshot> change)
    {
        try
        {
            await stateFile.UpdateAsync(change, CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogStateWriteFailed(logger, exception.GetType().Name);
        }
    }

    private async Task RecordOutcomeAsync(DateTimeOffset checkedAt, string summary, string? error)
    {
        try
        {
            await stateFile.UpdateAsync(
                snapshot => snapshot with
                {
                    LastCheckedAt = checkedAt,
                    LastSummary = summary,
                    LastError = error,
                },
                CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogStateWriteFailed(logger, exception.GetType().Name);
        }
    }

    private async Task NotifyBestEffortAsync(string title, string body)
    {
        Result<Unit, string> shown = await notifier.ShowAsync(title, body, CancellationToken.None);
        if (shown.IsFailure)
        {
            LogNotificationFailed(logger, shown.Error);
        }
    }

    private static RosterEntry? KeyHolder(Roster roster, CiRole role) =>
        roster.Entries.FirstOrDefault(entry => entry.CiRoles.Any(assignment => assignment.Role.Equals(role) && assignment.HasKey));

    private static DateTimeOffset KeySetCutoff(CiRoleAssignment assignment) =>
        assignment.KeySetAt
        ?? (assignment.KeySetOn is DateOnly on
            ? new DateTimeOffset(on.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
            : DateTimeOffset.MinValue);

    private static string BuildSummary(
        int cleared,
        int exhausted,
        int rotated,
        int disabled,
        int reenabled,
        bool rateLimited,
        List<string> notes)
    {
        if (rateLimited)
        {
            return "Stopped early on GitHub API rate limit.";
        }

        if (notes.Count > 0)
        {
            return string.Join(" ", notes);
        }

        List<string> parts = [];
        if (cleared > 0)
        {
            parts.Add($"cleared {cleared} reset account(s)");
        }

        if (exhausted > 0)
        {
            parts.Add($"marked {exhausted} exhausted account(s)");
        }

        if (rotated > 0)
        {
            parts.Add($"rotated {rotated} role(s)");
        }

        if (disabled > 0)
        {
            parts.Add($"disabled API keys in {disabled} org(s)");
        }

        if (reenabled > 0)
        {
            parts.Add($"re-enabled API keys in {reenabled} org(s)");
        }

        return parts.Count == 0
            ? "Checked API key credits; no rotation needed."
            : char.ToUpperInvariant(parts[0][0]) + parts[0][1..] + (parts.Count > 1 ? "; " + string.Join("; ", parts.Skip(1)) : string.Empty) + ".";
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Cleared expired API credit exhaustion on {Account}")]
    private static partial void LogCreditResetCleared(ILogger logger, string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Detected credit-stop on {Account} via {Secret} at {At}; marked API credit exhausted")]
    private static partial void LogCreditStopDetected(ILogger logger, string account, string secret, string at);

    [LoggerMessage(Level = LogLevel.Information, Message = "Auto-rotated {Roles} keyed role(s) in {Organization} to {Account}")]
    private static partial void LogRotated(ILogger logger, int roles, string organization, string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "Skipped API key auto-rotation in {Organization}; {SwitchName} is unset (fail-closed)")]
    private static partial void LogCostGateUnset(ILogger logger, string organization, string switchName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "All eligible promo API keys exhausted in {Organization}; updated {Updated}")]
    private static partial void LogDisabledAllExhausted(ILogger logger, string organization, string updated);

    [LoggerMessage(Level = LogLevel.Information, Message = "Promo API credit reset in {Organization}; promoted {Account} and updated {Updated}")]
    private static partial void LogReenabled(ILogger logger, string organization, string account, string updated);

    [LoggerMessage(Level = LogLevel.Warning, Message = "API key auto-rotation skipped: {Reason}")]
    private static partial void LogCatalogUnavailable(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not persist api-key-auto-rotation.json: {ExceptionType}")]
    private static partial void LogStateWriteFailed(ILogger logger, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Desktop notification for API key auto-rotation failed: {Reason}")]
    private static partial void LogNotificationFailed(ILogger logger, string reason);
}
