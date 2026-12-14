using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.App.Accounts;

internal readonly record struct ApiKeySwitchRead(bool Known, bool Disabled, bool RateLimited);

internal readonly record struct ApiKeySwitchWrite(bool Toggled, bool KeepOwnership, bool RateLimited, string UpdatedText);

/// <summary>
/// Evaluates and dual-writes the canonical cost-gate switch
/// (<c>METERED_API_KEYS_ENABLED</c>) alongside its Wave 2B–3 inverted legacy
/// alias (<c>CLAUDE_API_KEYS_DISABLED</c>), tolerating 404 when either variable
/// has not yet been provisioned or has already been retired.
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
            return new ApiKeySwitchRead(Known: false, Disabled: false, canonicalRead.Error.RateLimited);
        }

        List<string?> legacyValues = new(CostGate.InvertedLegacyAliases.Count);
        foreach (string alias in CostGate.InvertedLegacyAliases)
        {
            Result<string?, GhApiFailure> legacyRead = await reader.GetVariableAsync(
                VariablePath(organization, alias),
                cancellationToken);
            if (legacyRead.IsFailure)
            {
                errors.Add($"{organization}: could not read {alias}: {legacyRead.Error.Message}");
                return new ApiKeySwitchRead(Known: false, Disabled: false, legacyRead.Error.RateLimited);
            }

            legacyValues.Add(legacyRead.Value);
        }

        bool enabled = CostGate.IsActiveDuringCutover(canonicalRead.Value, [], legacyValues);
        return new ApiKeySwitchRead(Known: true, Disabled: !enabled, RateLimited: false);
    }

    public static async Task<ApiKeySwitchWrite> WriteDisabledAsync(
        IGhApiReader reader,
        IGhVariableWriter writer,
        string organization,
        bool disable,
        List<string> errors,
        CancellationToken cancellationToken)
    {
        List<(string Name, bool Value)> targets =
        [
            (CostGate.Name, !disable),
            .. CostGate.InvertedLegacyAliases.Select(alias => (alias, disable)),
        ];

        List<(string Name, bool Value, VariableVisibility Visibility)> existingTargets = [];
        bool readFailure = false;
        foreach ((string name, bool value) in targets)
        {
            Result<VariableVisibility, GhApiFailure> visibility = await reader.GetOrganizationVariableVisibilityAsync(
                organization,
                name,
                cancellationToken);
            if (visibility.IsSuccess)
            {
                existingTargets.Add((name, value, visibility.Value));
                continue;
            }

            if (visibility.Error.Status == 404)
            {
                continue;
            }

            errors.Add($"{organization}: could not read {name} visibility: {visibility.Error.Message}");
            if (visibility.Error.RateLimited)
            {
                return new ApiKeySwitchWrite(Toggled: false, KeepOwnership: false, RateLimited: true, string.Empty);
            }

            readFailure = true;
        }

        if (!disable && readFailure)
        {
            return new ApiKeySwitchWrite(Toggled: false, KeepOwnership: true, RateLimited: false, string.Empty);
        }

        if (existingTargets.Count == 0)
        {
            if (!readFailure)
            {
                errors.Add($"{organization}: neither {CostGate.Name} nor {string.Join(", ", CostGate.InvertedLegacyAliases)} is set in org {organization}; never creates it.");
            }

            return new ApiKeySwitchWrite(Toggled: false, KeepOwnership: false, RateLimited: false, string.Empty);
        }

        List<string> updated = [];
        int notFoundOnWrite = 0;
        bool writeFailure = false;
        foreach ((string name, bool value, VariableVisibility visibility) in existingTargets)
        {
            Result<Unit, GhApiFailure> written = await writer.SetOrganizationVariableAsync(
                organization,
                name,
                value,
                visibility,
                CancellationToken.None);
            if (written.IsSuccess)
            {
                updated.Add($"{name}={GhVariableWriter.Flag(value)}");
                continue;
            }

            if (written.Error.RateLimited)
            {
                errors.Add($"{organization}: could not set {name}={GhVariableWriter.Flag(value)}: {written.Error.Message}");
                return new ApiKeySwitchWrite(Toggled: false, KeepOwnership: disable && updated.Count > 0, RateLimited: true, string.Join(", ", updated));
            }

            if (written.Error.Status == 404)
            {
                notFoundOnWrite++;
                continue;
            }

            errors.Add($"{organization}: could not set {name}={GhVariableWriter.Flag(value)}: {written.Error.Message}");
            writeFailure = true;
        }

        if (updated.Count == 0 && !writeFailure && notFoundOnWrite > 0)
        {
            errors.Add($"{organization}: no existing API key switch could be updated in org {organization} (HTTP 404).");
        }

        bool toggled = updated.Count > 0 && !readFailure && !writeFailure;
        return new ApiKeySwitchWrite(toggled, KeepOwnership: disable && updated.Count > 0, RateLimited: false, string.Join(", ", updated));
    }

    private static string VariablePath(string organization, string name) =>
        "orgs/" + organization + "/actions/variables/" + name;
}
