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

            (CreditStopArtifact? stop, string? hitSecret, bool rateLimited) = await FindCreditStopAsync(heldKeyed, repositories, errors, cancellationToken);
            if (rateLimited)
            {
                return (detected, true);
            }

            if (stop is not null)
            {
                DateTimeOffset exhaustedAt = stop.CreatedAt;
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

    private async Task<(CreditStopArtifact? Stop, string? Secret, bool RateLimited)> FindCreditStopAsync(
        List<CiRoleAssignment> heldKeyed,
        IReadOnlyList<string> repositories,
        List<string> errors,
        CancellationToken cancellationToken)
    {
        foreach ((CiRoleAssignment assignment, string repository) in heldKeyed.SelectMany(_ => repositories, static (assignment, repository) => (assignment, repository)))
        {
            string secretName = assignment.Role.KeySecretName!;
            Result<IReadOnlyList<CreditStopArtifact>, GhApiFailure> artifacts =
                await reader.ListRepositoryCreditStopArtifactsAsync(repository, secretName, cancellationToken);
            if (artifacts.IsFailure)
            {
                errors.Add($"{repository} ({secretName}): {artifacts.Error.Message}");
                if (artifacts.Error.RateLimited)
                {
                    return (null, null, true);
                }

                continue;
            }

            DateTimeOffset cutoff = KeySetCutoff(assignment);
            if (artifacts.Value.LastOrDefault(artifact => artifact.CreatedAt > cutoff) is CreditStopArtifact newest)
            {
                return (newest, secretName, false);
            }
        }

        return (null, null, false);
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
        KeyTransfer transfer,
        Func<Task<Result<Unit, string>>> maySend,
        List<string> errors,
        CancellationToken cancellationToken)
    {
        Result<(int Sent, bool RateLimited), AssignRefusal> held = await assignJobs.HoldingAllAsync(
            transfer.Roles,
            () => SendKeyAsync(transfer, maySend, errors, cancellationToken));
        if (held.IsFailure)
        {
            errors.Add(held.Error.Message);
            return (0, false);
        }

        return held.Value;
    }

    private async Task<(int Sent, bool RateLimited)> SendKeyAsync(
        KeyTransfer transfer,
        Func<Task<Result<Unit, string>>> maySend,
        List<string> errors,
        CancellationToken cancellationToken)
    {
        List<(CiRole Role, SecretTarget Secret, string Value)> writes = [];
        foreach ((CiRole role, CiTokenSecret? keySecret) in transfer.Roles.Select(static role => (role, role.KeySecret)))
        {
            if (keySecret is null)
            {
                continue;
            }

            Result<SecretTarget, GhApiFailure> access = await reader.ReadAccessAsync(keySecret, cancellationToken);
            if (access.IsSuccess)
            {
                writes.Add((role, access.Value, transfer.ApiKey));
                continue;
            }

            errors.Add($"{keySecret}: {access.Error.Message}");
            if (access.Error.RateLimited)
            {
                return (0, true);
            }
        }

        SecretWriteBatch<CiRole> batch = await SecretWrites.SendAsync(
            writes,
            secretWriter,
            clock,
            onSet: static (_, _) => { },
            onFailed: static (_, _) => { },
            maySend);
        errors.AddRange(batch.Failed);
        if (batch.Sent.Count == 0)
        {
            return (0, batch.RateLimited);
        }

        await RecordSentKeysAsync(transfer.Account.Email, batch);
        bool markRateLimited = await MarkCreditResetAsync(transfer, batch);
        return (batch.Sent.Count, batch.RateLimited || markRateLimited);
    }

    private async Task RecordSentKeysAsync(AccountEmail account, SecretWriteBatch<CiRole> batch)
    {
        var setOn = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        await rosterFile.UpdateAsync(
            current => current.Find(account) is RosterEntry existing
                ? current.With(batch.Sent.Aggregate(existing, (entry, sent) => entry.ClaimingKey(sent.Item, setOn, sent.SetAt)))
                : current,
            CancellationToken.None,
            via: LaneVia.AutoRotate);
    }

    private async Task<bool> MarkCreditResetAsync(KeyTransfer transfer, SecretWriteBatch<CiRole> batch)
    {
        if (!transfer.StampSynchronously)
        {
            marks.Start(batch.Sent.Select(static item => item.Secret.Secret), batch.RateLimited);
            return false;
        }

        return !batch.RateLimited && await KeyCreditReset.MarkAsync([transfer.Organization], reader, variableWriter, clock, logger);
    }

    private sealed record KeyTransfer(
        string Organization,
        IReadOnlyList<CiRole> Roles,
        RosterEntry Account,
        string ApiKey,
        bool StampSynchronously);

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
            return RecordGateFailure(
                visibility.Error,
                errors,
                whenAbsent: $"{organization}: {CostGate.Name} is not set in org {organization}; never creates it.",
                otherwise: $"{organization}: could not read {CostGate.Name} visibility: {visibility.Error.Message}");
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
        if (written.IsSuccess ? running : recorded)
        {
            _ = await TrySetAutoDisabledAsync(organization, disabled: false, errors);
        }

        if (written.IsFailure)
        {
            return RecordGateFailure(
                written.Error,
                errors,
                whenAbsent: $"{organization}: {CostGate.Name} could not be updated in org {organization} (HTTP 404).",
                otherwise: $"{organization}: could not set {CostGate.Name}={GhVariableWriter.Flag(running)}: {written.Error.Message}");
        }

        return confirmed ? CostGateWrite.Written : CostGateWrite.WrittenWithoutRecord;
    }

    private static CostGateWrite RecordGateFailure(GhApiFailure failure, List<string> errors, string whenAbsent, string otherwise)
    {
        errors.Add(failure.Status == 404 ? whenAbsent : otherwise);
        return failure.RateLimited ? CostGateWrite.RateLimited : CostGateWrite.NotWritten;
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

    private async Task NotifyUnexpectedValueOnceAsync(string organization)
    {
        if (stateFile.Snapshot.IsUnexpectedValueNotified(organization))
        {
            return;
        }

        await TryUpdateMarksAsync(snapshot => snapshot.WithUnexpectedValueNotified(organization, notified: true));
        await NotifyBestEffortAsync("API key switch needs fixing", $"{organization}: exhausted keys were not rotated. Set {CostGate.Name} to lowercase true or false.");
    }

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
