using System.Collections.Immutable;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.App.Accounts;

/// <summary>
/// The paid-key switches as read together. <paramref name="Unexpected"/> means one of
/// them holds neither <c>true</c> nor <c>false</c>. A pass may then stop keys, but never
/// rotates them or turns them back on, and <paramref name="Disabled"/> is true only when
/// the canonical switch is <c>false</c>. <paramref name="Values"/> holds every switch
/// as it was read, null when missing.
/// </summary>
internal readonly record struct ApiKeySwitchRead(
    bool Known,
    bool Disabled,
    bool AllUnset,
    IReadOnlySet<string> ActiveVariables,
    bool RateLimited,
    bool Unexpected = false,
    IReadOnlyDictionary<string, string?>? Values = null)
{
    public bool HasActiveTargets => ActiveVariables.Count > 0;
}

internal readonly record struct ApiKeySwitchTarget(string Name, bool Value, VariableVisibility Visibility);

internal readonly record struct ApiKeySwitchDiscovery(
    bool Ok,
    bool RateLimited,
    IReadOnlyList<ApiKeySwitchTarget> Targets)
{
    /// <summary>A read failed and the canonical switch is not among the targets, so a disable could miss it.</summary>
    public bool CanonicalUnread => !Ok && Targets.All(static target => target.Name != ApiKeySwitchBridge.CostGate.Name);
}

internal readonly record struct ApiKeySwitchWrite(
    bool Toggled,
    bool KeepOwnership,
    bool RateLimited,
    IReadOnlyList<string> WrittenNames,
    string UpdatedText,
    string? Refusal = null);

/// <summary>
/// Evaluates, reconciles, and dual-writes the canonical cost-gate switch
/// (<c>METERED_API_KEYS_ENABLED</c>) alongside its Wave 2B–3 aliases
/// (<c>CLAUDE_API_KEYS_DISABLED</c>), tolerating 404 when a variable is absent
/// and tracking exact managed variable names across disable and re-enable passes.
/// </summary>
internal static class ApiKeySwitchBridge
{
    public static ConfigurationSwitchDefinition CostGate => ConfigurationSwitchCatalog.Default.CostGate;

    public static async Task<ApiKeySwitchRead> ReadAsync(
        IGhApiReader reader,
        string organization,
        List<string> errors,
        CancellationToken cancellationToken)
    {
        Result<string?, GhApiFailure> canonicalRead = await reader.GetVariableAsync(
            VariablePath(organization, CostGate.Name),
            cancellationToken);
        if (canonicalRead.IsFailure)
        {
            errors.Add($"{organization}: could not read {CostGate.Name}: {canonicalRead.Error.Message}");
            return new ApiKeySwitchRead(Known: false, Disabled: false, AllUnset: false, ImmutableHashSet<string>.Empty, canonicalRead.Error.RateLimited);
        }

        List<string?> samePolarityValues = new(CostGate.LegacyAliases.Count);
        foreach (string alias in CostGate.LegacyAliases)
        {
            Result<string?, GhApiFailure> legacyRead = await reader.GetVariableAsync(
                VariablePath(organization, alias),
                cancellationToken);
            if (legacyRead.IsFailure)
            {
                errors.Add($"{organization}: could not read {alias}: {legacyRead.Error.Message}");
                return new ApiKeySwitchRead(Known: false, Disabled: false, AllUnset: false, ImmutableHashSet<string>.Empty, legacyRead.Error.RateLimited);
            }

            samePolarityValues.Add(legacyRead.Value);
        }

        List<string?> invertedValues = new(CostGate.InvertedLegacyAliases.Count);
        foreach (string alias in CostGate.InvertedLegacyAliases)
        {
            Result<string?, GhApiFailure> legacyRead = await reader.GetVariableAsync(
                VariablePath(organization, alias),
                cancellationToken);
            if (legacyRead.IsFailure)
            {
                errors.Add($"{organization}: could not read {alias}: {legacyRead.Error.Message}");
                return new ApiKeySwitchRead(Known: false, Disabled: false, AllUnset: false, ImmutableHashSet<string>.Empty, legacyRead.Error.RateLimited);
            }

            invertedValues.Add(legacyRead.Value);
        }

        bool unexpected = false;
        Dictionary<string, string?> values = new(StringComparer.Ordinal);
        foreach ((string name, string? value) in CostGate.LegacyAliases.Zip(samePolarityValues)
            .Concat(CostGate.InvertedLegacyAliases.Zip(invertedValues))
            .Prepend((CostGate.Name, canonicalRead.Value)))
        {
            values[name] = value;
            if (value is not (null or "true" or "false"))
            {
                errors.Add($"{organization}: {name} holds an unexpected value; use lowercase true or false.");
                unexpected = true;
            }
        }

        bool disabled = unexpected
            ? canonicalRead.Value == CostGate.StoppedValueText
            : !CostGate.IsActiveDuringCutover(canonicalRead.Value, samePolarityValues, invertedValues);
        bool allUnset = canonicalRead.Value is null
            && samePolarityValues.All(static value => value is null)
            && invertedValues.All(static value => value is null);
        HashSet<string> activeVariables = new(StringComparer.Ordinal);
        if (canonicalRead.Value is not null && CostGate.IsRunning(canonicalRead.Value))
        {
            activeVariables.Add(CostGate.Name);
        }

        for (int index = 0; index < CostGate.LegacyAliases.Count; index++)
        {
            if (samePolarityValues[index] is { } value && CostGate.IsRunning(value))
            {
                activeVariables.Add(CostGate.LegacyAliases[index]);
            }
        }

        for (int index = 0; index < CostGate.InvertedLegacyAliases.Count; index++)
        {
            if (invertedValues[index] is { } value && CostGate.IsRunningInverted(value))
            {
                activeVariables.Add(CostGate.InvertedLegacyAliases[index]);
            }
        }

        return new ApiKeySwitchRead(Known: true, disabled, allUnset, activeVariables, RateLimited: false, unexpected, values);
    }

    /// <summary>
    /// The targets in the order they are written: the canonical switch first when
    /// disabling and last when enabling, so keys stay off if an enable stops halfway.
    /// </summary>
    public static async Task<ApiKeySwitchDiscovery> DiscoverExistingTargetsAsync(
        IGhApiReader reader,
        string organization,
        bool disable,
        IReadOnlyCollection<string>? allowedNames,
        List<string> errors,
        CancellationToken cancellationToken)
    {
        (string Name, bool Value) canonical = (CostGate.Name, !disable);
        List<(string Name, bool Value)> candidates =
        [
            .. CostGate.LegacyAliases.Select(alias => (alias, !disable)),
            .. CostGate.InvertedLegacyAliases.Select(alias => (alias, disable)),
        ];
        candidates.Insert(disable ? 0 : candidates.Count, canonical);

        List<ApiKeySwitchTarget> existing = [];
        bool readFailure = false;
        foreach ((string name, bool value) in candidates)
        {
            if (allowedNames is not null && !allowedNames.Contains(name, StringComparer.Ordinal))
            {
                continue;
            }

            Result<VariableVisibility, GhApiFailure> visibility = await reader.GetOrganizationVariableVisibilityAsync(
                organization,
                name,
                cancellationToken);
            if (visibility.IsSuccess)
            {
                existing.Add(new ApiKeySwitchTarget(name, value, visibility.Value));
                continue;
            }

            if (visibility.Error.Status == 404)
            {
                continue;
            }

            errors.Add($"{organization}: could not read {name} visibility: {visibility.Error.Message}");
            if (visibility.Error.RateLimited)
            {
                return new ApiKeySwitchDiscovery(Ok: false, RateLimited: true, existing);
            }

            readFailure = true;
        }

        return new ApiKeySwitchDiscovery(!readFailure, RateLimited: false, existing);
    }

    /// <param name="mayWrite">
    /// Asked before each write with the next target and those already written; a
    /// failure stops the rest. Null writes every target, as a disable does.
    /// </param>
    /// <param name="aliasesNeedCanonical">
    /// Writes the aliases only once the canonical switch is written or found
    /// missing. For a disable kept without a record: the next pass then still
    /// reads the keys as enabled and tries again.
    /// </param>
    public static async Task<ApiKeySwitchWrite> WriteTargetsAsync(
        IGhVariableWriter writer,
        string organization,
        bool disable,
        ApiKeySwitchDiscovery discovery,
        List<string> errors,
        bool aliasesNeedCanonical = false,
        Func<ApiKeySwitchTarget, IReadOnlyList<ApiKeySwitchTarget>, Task<Result<Unit, string>>>? mayWrite = null)
    {
        if (discovery.RateLimited)
        {
            return new ApiKeySwitchWrite(Toggled: false, KeepOwnership: false, RateLimited: true, [], string.Empty);
        }

        if (!disable && !discovery.Ok)
        {
            return new ApiKeySwitchWrite(Toggled: false, KeepOwnership: true, RateLimited: false, [], string.Empty);
        }

        if (disable && discovery.CanonicalUnread)
        {
            return new ApiKeySwitchWrite(Toggled: false, KeepOwnership: false, RateLimited: false, [], string.Empty);
        }

        if (discovery.Targets.Count == 0)
        {
            if (discovery.Ok)
            {
                errors.Add($"{organization}: neither {CostGate.Name} nor any legacy alias is set in org {organization}; never creates it.");
            }

            return new ApiKeySwitchWrite(Toggled: false, KeepOwnership: false, RateLimited: false, [], string.Empty);
        }

        List<ApiKeySwitchTarget> writtenTargets = [];
        List<string> writtenNames = [];
        List<string> updated = [];
        int notFoundOnWrite = 0;
        bool writeFailure = false;
        foreach (ApiKeySwitchTarget target in discovery.Targets)
        {
            if (mayWrite is not null && await mayWrite(target, writtenTargets) is { IsFailure: true } refused)
            {
                errors.Add($"{organization}: did not set {target.Name}={GhVariableWriter.Flag(target.Value)}: {refused.Error}");
                return new ApiKeySwitchWrite(
                    Toggled: false,
                    KeepOwnership: false,
                    RateLimited: refused.Error == GhSecretWriter.RateLimitMessage,
                    writtenNames,
                    string.Join(", ", updated),
                    refused.Error);
            }

            Result<Unit, GhApiFailure> written = await writer.SetOrganizationVariableAsync(
                organization,
                target.Name,
                target.Value,
                target.Visibility,
                CancellationToken.None);
            if (written.IsSuccess)
            {
                writtenTargets.Add(target);
                writtenNames.Add(target.Name);
                updated.Add($"{target.Name}={GhVariableWriter.Flag(target.Value)}");
                continue;
            }

            if (written.Error.RateLimited)
            {
                errors.Add($"{organization}: could not set {target.Name}={GhVariableWriter.Flag(target.Value)}: {written.Error.Message}");
                return new ApiKeySwitchWrite(
                    Toggled: false,
                    KeepOwnership: disable && updated.Count > 0,
                    RateLimited: true,
                    writtenNames,
                    string.Join(", ", updated));
            }

            if (written.Error.Status == 404)
            {
                notFoundOnWrite++;
                continue;
            }

            errors.Add($"{organization}: could not set {target.Name}={GhVariableWriter.Flag(target.Value)}: {written.Error.Message}");
            writeFailure = true;
            if (aliasesNeedCanonical && target.Name == CostGate.Name)
            {
                break;
            }
        }

        if (updated.Count == 0 && !writeFailure && notFoundOnWrite > 0)
        {
            errors.Add($"{organization}: no existing API key switch could be updated in org {organization} (HTTP 404).");
        }

        bool toggled = updated.Count > 0 && discovery.Ok && !writeFailure;
        return new ApiKeySwitchWrite(
            toggled,
            KeepOwnership: disable && (updated.Count > 0 || !discovery.Ok),
            RateLimited: false,
            writtenNames,
            string.Join(", ", updated));
    }

    private static string VariablePath(string organization, string name) =>
        "orgs/" + organization + "/actions/variables/" + name;
}
