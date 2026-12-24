using System.Globalization;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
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
/// spare, sets <c>METERED_API_KEYS_ENABLED=false</c> when zero eligible spares
/// remain, and re-enables it (<c>true</c>) once a reset account becomes eligible again.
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
    ILogger<ApiKeyAutoRotationCoordinator> logger,
    FleetRuntimeConfig? runtimeConfig = null,
    FleetHolderReader? holderReader = null) : IDisposable
{
    private const int FailedStopPassesBeforeNotifying = 2;
    private const string ManualStart = " The tool will not turn API keys back on. Once credit is available, do it by hand.";

    private readonly SemaphoreSlim _passGate = new(1, 1);

    private static ConfigurationSwitchDefinition CostGate => ConfigurationSwitchCatalog.Default.CostGate;

    public bool IsEnabled => runtimeConfig?.ApiKeyAutoRotationEnabled
        ?? (configuration.ApiKeyAutoRotation?.Enabled == true);

    public TimeSpan PollInterval => TimeSpan.FromMinutes(
        runtimeConfig?.ApiKeyAutoRotationPollIntervalMinutes
        ?? configuration.ApiKeyAutoRotation?.PollIntervalMinutes
        ?? ApiKeyAutoRotationConfiguration.DefaultPollIntervalMinutes);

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
        HashSet<string> failedStops = new(StringComparer.OrdinalIgnoreCase);

        foreach ((string organization, List<CiRole> orgRoles) in rolesByOrg.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            Result<string?, GhApiFailure> costGateRead = await ReadCostGateAsync(organization, errors, cancellationToken);
            if (costGateRead.IsFailure)
            {
                if (costGateRead.Error.RateLimited)
                {
                    rateLimited = true;
                    break;
                }

                if (stateFile.Snapshot.FailedStopPassesFor(organization) > 0)
                {
                    failedStops.Add(organization);
                    await CountFailedStopAsync(organization);
                }

                continue;
            }

            bool unexpected = IsUnexpected(costGateRead.Value);
            if (unexpected)
            {
                errors.Add($"{organization}: {CostGate.Name} holds an unexpected value; use lowercase true or false.");
            }
            else if (stateFile.Snapshot.IsUnexpectedValueNotified(organization))
            {
                await TryUpdateMarksAsync(snapshot => snapshot.WithUnexpectedValueNotified(organization, notified: false));
            }

            if (stateFile.Snapshot.IsRecordDropped(organization) || (unexpected && stateFile.Snapshot.IsAutoDisabled(organization)))
            {
                await TryUpdateMarksAsync(snapshot => snapshot.WithoutAutoDisabled(organization));
                if (unexpected || costGateRead.Value == CostGate.StoppedValueText)
                {
                    string note = $"{organization}: the record of an earlier disable can't be used, so the tool will not turn API keys back on. If they should be on once credit is available, do it by hand.";
                    notes.Add(note);
                    await NotifyBestEffortAsync("API keys need a manual start", note);
                }
            }

            if (costGateRead.Value is null)
            {
                if (stateFile.Snapshot.IsAutoDisabled(organization))
                {
                    _ = await TrySetAutoDisabledAsync(organization, disabled: false, errors);
                }

                notes.Add($"Skipped API key rotation in {organization}: {CostGate.Name} is unset (fail-closed).");
                LogCostGateUnset(logger, organization, CostGate.Name);
                continue;
            }

            if (unexpected || CostGate.IsRunning(costGateRead.Value))
            {
                if (stateFile.Snapshot.IsAutoDisabled(organization))
                {
                    _ = await TrySetAutoDisabledAsync(organization, disabled: false, errors);
                }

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
                if (unexpected && spare is not null)
                {
                    notes.Add($"Did not rotate {exhaustedRoles.Count} exhausted role(s) in {organization}: {CostGate.Name} holds an unexpected value.");
                    await NotifyUnexpectedValueOnceAsync(organization);
                }
                else if (spare is (RosterEntry nextAccount, string nextKey))
                {
                    (int sent, bool writeRateLimited) = await RotateRolesAsync(organization, exhaustedRoles, nextAccount, nextKey, stampSynchronously: false, () => StillAsReadAsync(organization, costGateRead.Value, ownsDisable: false, errors), errors, cancellationToken);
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
                    if (anyUnexhaustedHolder)
                    {
                        string note = $"No eligible spare API key available in {organization}; {exhaustedRoles.Count} role(s) remain exhausted while other role(s) still hold credit.";
                        notes.Add(note);
                    }
                    else
                    {
                        CostGateWrite write = await TrySetCostGateAsync(organization, costGateRead.Value, running: false, errors, cancellationToken);
                        if (write is CostGateWrite.Written or CostGateWrite.WrittenWithoutRecord)
                        {
                            orgsDisabled++;
                            string updatedText = $"{CostGate.Name}={CostGate.StoppedValueText}";
                            string note = $"All eligible promo API keys exhausted; set {updatedText} in {organization}."
                                + (write == CostGateWrite.Written ? string.Empty : ManualStart);
                            notes.Add(note);
                            LogDisabledAllExhausted(logger, organization, updatedText);
                            await NotifyBestEffortAsync("API keys disabled", note);
                        }
                        else if (write == CostGateWrite.NotWritten)
                        {
                            notes.Add($"Did not disable API keys in {organization}: see the error. The next check tries again.");
                            failedStops.Add(organization);
                            await CountFailedStopAsync(organization);
                        }
                        else if (write == CostGateWrite.RateLimited)
                        {
                            rateLimited = true;
                            break;
                        }
                    }
                }
            }
            else if (stateFile.Snapshot.IsAutoDisabled(organization))
            {
                roster = await rosterFile.ReadAsync(cancellationToken);
                (RosterEntry Account, string ApiKey)? spare = await SelectTopSpareAsync(roster, isKeyed, now, cancellationToken);
                if (spare is not (RosterEntry freshAccount, string freshKey))
                {
                    continue;
                }

                List<CiRole> rolesToPush = [.. orgRoles.Where(role => KeyHolder(roster, role)?.Email != freshAccount.Email)];
                bool readyToReenable = true;
                if (rolesToPush.Count > 0)
                {
                    (int sent, bool writeRateLimited) = await RotateRolesAsync(organization, rolesToPush, freshAccount, freshKey, stampSynchronously: true, () => StillAsReadAsync(organization, costGateRead.Value, ownsDisable: true, errors), errors, cancellationToken);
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
                    CostGateWrite write = await TrySetCostGateAsync(organization, costGateRead.Value, running: true, errors, cancellationToken);
                    if (write == CostGateWrite.Written)
                    {
                        orgsReenabled++;
                        string updatedText = $"{CostGate.Name}={CostGate.RunningValueText}";
                        string note = $"Promo API credit available on {freshAccount.Email.Value}; set {updatedText} in {organization}.";
                        notes.Add(note);
                        LogReenabled(logger, organization, freshAccount.Email.Value, updatedText);
                        await NotifyBestEffortAsync("API keys re-enabled", note);
                    }

                    if (write == CostGateWrite.RateLimited)
                    {
                        rateLimited = true;
                        break;
                    }
                }
            }
        }

        if (!rateLimited)
        {
            await ForgetFailedStopsAsync(rolesByOrg.Keys.Except(failedStops));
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
                foreach (RosterEntry entry in roster.Entries.Where(entry => ApiCreditPool.HasReset(entry, now)))
                {
                    cleared.Add(entry.Email);
                    current = current.With(entry with { ApiCreditExhaustedAt = null });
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
        roles.UnionWith(
            roster.Entries
                .SelectMany(static entry => entry.CiRoles)
                .Select(static assignment => assignment.Role)
                .Where(role => role.Scope == CiSecretScope.Organization && isKeyed(role) && role.KeySecretName is not null));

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
        IReadOnlyList<FleetHolder> activeHolders = holderReader is not null
            ? await holderReader.ReadActiveHoldersAsync(cancellationToken)
            : [];
        ConflictPolicy conflictPolicy = (runtimeConfig?.CiAutomation ?? configuration.EffectiveCiAutomation).AvoidLocalLiveHolders
            ? ConflictPolicy.AvoidLiveHolders
            : ConflictPolicy.AllowOverlap;

        Dictionary<AccountEmail, string> storedKeys = [];
        foreach (RosterEntry entry in roster.Entries)
        {
            ExtraUsageState? extraUsage = quota.MergedFor(entry.Email)?.Merged.ExtraUsage;
            if (!ApiCreditPool.Evaluate(entry, extraUsage, hasStoredKey: true, now, activeHolders, conflictPolicy).Eligible)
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
            now,
            activeHolders,
            conflictPolicy);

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

    private enum CostGateWrite
    {
        NotWritten,
        RateLimited,
        Written,
        WrittenWithoutRecord,
    }

    private static bool IsUnexpected(string? costGate) => costGate is not (null or "true" or "false");

    private async Task<Result<string?, GhApiFailure>> ReadCostGateAsync(string organization, List<string> errors, CancellationToken cancellationToken)
    {
        Result<string?, GhApiFailure> read = await reader.GetVariableAsync(GitHubScopeTarget.Organization(organization), CostGate.Name, cancellationToken);
        if (read.IsFailure)
        {
            errors.Add($"{organization}: could not read {CostGate.Name}: {read.Error.Message}");
        }

        return read;
    }

    /// <summary>
    /// Reads the switch and the tool's own record again and fails when either no
    /// longer is what the pass decided on. Asked before each step that pushes a key,
    /// turns keys on, or records a disable as the tool's own, so a change made
    /// during the pass wins. A value other than the tool's own stop also ends its
    /// record; after an unexpected one the next pass notifies.
    /// </summary>
    private async Task<Result<Unit, string>> StillAsReadAsync(string organization, string? costGate, bool ownsDisable, List<string> errors)
    {
        Result<string?, GhApiFailure> now = await ReadCostGateAsync(organization, errors, CancellationToken.None);
        if (now.IsFailure)
        {
            return Result<Unit, string>.Failure(now.Error.RateLimited ? GhSecretWriter.RateLimitMessage : $"{CostGate.Name} could not be read again.");
        }

        if (now.Value != CostGate.StoppedValueText && stateFile.Snapshot.IsAutoDisabled(organization))
        {
            await TryUpdateMarksAsync(snapshot => IsUnexpected(now.Value)
                ? snapshot.WithRecordDropped(organization)
                : snapshot.WithoutAutoDisabled(organization));
        }

        return now.Value == costGate && stateFile.Snapshot.IsAutoDisabled(organization) == ownsDisable
            ? Result<Unit, string>.Success(Unit.Value)
            : Result<Unit, string>.Failure($"{CostGate.Name} was changed during this check.");
    }

    /// <summary>
    /// Writes the switch when it is still as <paramref name="costGate"/> was read. A
    /// disable is also written when that can't be confirmed, but then without a
    /// record, because the record is what lets a later pass turn keys back on.
    /// </summary>
    private async Task<CostGateWrite> TrySetCostGateAsync(
        string organization,
        string? costGate,
        bool running,
        List<string> errors,
        CancellationToken cancellationToken)
    {
        Result<VariableVisibility, GhApiFailure> visibility = await reader.GetOrganizationVariableVisibilityAsync(
            organization,
            CostGate.Name,
            cancellationToken);
        if (visibility.IsFailure)
        {
            errors.Add(visibility.Error.Status == 404
                ? $"{organization}: {CostGate.Name} is not set in org {organization}; never creates it."
                : $"{organization}: could not read {CostGate.Name} visibility: {visibility.Error.Message}");
            return visibility.Error.RateLimited ? CostGateWrite.RateLimited : CostGateWrite.NotWritten;
        }

        bool confirmed = !IsUnexpected(costGate);
        if (confirmed && await StillAsReadAsync(organization, costGate, ownsDisable: running, errors) is { IsFailure: true } changed)
        {
            if (changed.Error == GhSecretWriter.RateLimitMessage)
            {
                return CostGateWrite.RateLimited;
            }

            if (running)
            {
                errors.Add($"{organization}: did not set {CostGate.Name}={CostGate.RunningValueText}: {changed.Error}");
                return CostGateWrite.NotWritten;
            }

            confirmed = false;
        }

        bool recorded = !running && confirmed;
        if (recorded && !await TrySetAutoDisabledAsync(organization, disabled: true, errors))
        {
            await TryUpdateMarksAsync(snapshot => snapshot.WithoutAutoDisabled(organization));
            return CostGateWrite.NotWritten;
        }

        Result<Unit, GhApiFailure> written = await variableWriter.SetOrganizationVariableAsync(
            organization,
            CostGate.Name,
            running,
            visibility.Value,
            CancellationToken.None);
        if (written.IsSuccess)
        {
            if (running)
            {
                _ = await TrySetAutoDisabledAsync(organization, disabled: false, errors);
            }

            return confirmed ? CostGateWrite.Written : CostGateWrite.WrittenWithoutRecord;
        }

        if (recorded)
        {
            _ = await TrySetAutoDisabledAsync(organization, disabled: false, errors);
        }

        string flag = GhVariableWriter.Flag(running);
        errors.Add(written.Error.Status == 404
            ? $"{organization}: {CostGate.Name} could not be updated in org {organization} (HTTP 404)."
            : $"{organization}: could not set {CostGate.Name}={flag}: {written.Error.Message}");
        return written.Error.RateLimited ? CostGateWrite.RateLimited : CostGateWrite.NotWritten;
    }

    private async Task<bool> TrySetAutoDisabledAsync(
        string organization,
        bool disabled,
        List<string> errors)
    {
        string? failure = await TryUpdateMarksAsync(snapshot => disabled
            ? snapshot.WithAutoDisabled(organization)
            : snapshot.WithoutAutoDisabled(organization));
        if (failure is null)
        {
            return true;
        }

        errors.Add($"{organization}: could not persist auto-rotation state ({failure}); {CostGate.Name} was not changed.");
        return false;
    }

    /// <summary>One notification per organization until its switch holds a normal value again, also across a restart.</summary>
    private async Task NotifyUnexpectedValueOnceAsync(string organization)
    {
        if (stateFile.Snapshot.IsUnexpectedValueNotified(organization))
        {
            return;
        }

        await TryUpdateMarksAsync(snapshot => snapshot.WithUnexpectedValueNotified(organization, notified: true));
        await NotifyBestEffortAsync("API key switch needs fixing", $"{organization}: exhausted keys were not rotated. Set {CostGate.Name} to lowercase true or false.");
    }

    /// <summary>One notification per organization, on the second pass in a row in which a disable failed.</summary>
    private async Task CountFailedStopAsync(string organization)
    {
        int passes = stateFile.Snapshot.FailedStopPassesFor(organization) + 1;
        if (passes > FailedStopPassesBeforeNotifying)
        {
            return;
        }

        await TryUpdateMarksAsync(snapshot => snapshot.WithFailedStopPasses(organization, passes));
        if (passes == FailedStopPassesBeforeNotifying)
        {
            await NotifyBestEffortAsync("API keys not disabled", $"{organization}: no credit was left, but {CostGate.Name} could not be turned off in two checks in a row. The tool keeps trying. If there is still no credit, set it to lowercase {CostGate.StoppedValueText} by hand.");
        }
    }

    private async Task ForgetFailedStopsAsync(IEnumerable<string> organizations)
    {
        foreach (string organization in organizations.Where(name => stateFile.Snapshot.FailedStopPassesFor(name) > 0))
        {
            await TryUpdateMarksAsync(snapshot => snapshot.WithFailedStopPasses(organization, passes: 0));
        }
    }

    private async Task RecordOutcomeAsync(DateTimeOffset checkedAt, string summary, string? error) =>
        await TryUpdateMarksAsync(snapshot => snapshot with
        {
            LastCheckedAt = checkedAt,
            LastSummary = summary,
            LastError = error,
        });

    /// <summary>Null once the state file is written, or the type name of the failure, which is logged.</summary>
    private async Task<string?> TryUpdateMarksAsync(Func<ApiKeyAutoRotationSnapshot, ApiKeyAutoRotationSnapshot> change)
    {
        try
        {
            await stateFile.UpdateAsync(change, CancellationToken.None);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            string failure = exception.GetType().Name;
            LogStateWriteFailed(logger, failure);
            return failure;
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

        if (parts.Count == 0)
        {
            return "Checked API key credits; no rotation needed.";
        }

        string joined = string.Join("; ", parts);
        return char.ToUpperInvariant(joined[0]) + joined[1..] + ".";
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
