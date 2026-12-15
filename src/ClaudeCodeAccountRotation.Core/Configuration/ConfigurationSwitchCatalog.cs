using System.Reflection;

namespace ClaudeCodeAccountRotation.Core.Configuration;

/// <summary>Where a configuration switch variable lives in GitHub Actions.</summary>
public enum ConfigurationSwitchScope
{
    Organization,
    Repository,
}

/// <summary>Canonical suffix polarity of a configuration switch.</summary>
public enum ConfigurationSwitchPolarity
{
    Enabled,
    Disabled,
}

/// <summary>
/// One canonical configuration switch from <c>switches.json</c>, including its
/// polarity, fail-closed unset rule, override scopes, and Wave 2B–3 cutover aliases.
/// </summary>
public sealed record ConfigurationSwitchDefinition(
    string Name,
    ConfigurationSwitchScope Scope,
    IReadOnlyList<ConfigurationSwitchScope> OverrideScopes,
    string Kind,
    ConfigurationSwitchPolarity Polarity,
    bool FailClosed,
    string UnsetState,
    string ActivationValue,
    IReadOnlyList<string> LegacyAliases,
    IReadOnlyList<string> InvertedLegacyAliases,
    string Description)
{
    public bool RunningValue => Polarity == ConfigurationSwitchPolarity.Enabled;

    public string StoppedValueText => RunningValue ? "false" : "true";

    public string RunningValueText => RunningValue ? "true" : "false";

    public bool CanExistAt(ConfigurationSwitchScope scope) =>
        Scope == scope || OverrideScopes.Contains(scope);

    public bool IsRunning(string? value)
    {
        bool active = string.Equals(value, ActivationValue, StringComparison.Ordinal);
        return Polarity == ConfigurationSwitchPolarity.Enabled ? active : !active;
    }

    public bool IsRunningInverted(string? value)
    {
        bool active = string.Equals(value, ActivationValue, StringComparison.Ordinal);
        return Polarity == ConfigurationSwitchPolarity.Enabled ? !active : active;
    }

    /// <summary>
    /// Evaluates canonical and legacy cutover values together, failing closed when a
    /// fail-closed switch is unset across both canonical and legacy aliases or when
    /// any present variable places the governed capability in a stopped state.
    /// </summary>
    public bool IsActiveDuringCutover(
        string? canonicalValue,
        IReadOnlyList<string?> legacyValues,
        IReadOnlyList<string?> invertedLegacyValues)
    {
        ArgumentNullException.ThrowIfNull(legacyValues);
        ArgumentNullException.ThrowIfNull(invertedLegacyValues);

        bool anyInvertedPresent = false;
        bool anyInvertedActive = false;
        foreach (string? raw in invertedLegacyValues)
        {
            if (raw is null)
            {
                continue;
            }

            anyInvertedPresent = true;
            if (!IsRunningInverted(raw))
            {
                return false;
            }

            anyInvertedActive = true;
        }

        bool anyLegacyPresent = false;
        foreach (string? raw in legacyValues)
        {
            if (raw is null)
            {
                continue;
            }

            anyLegacyPresent = true;
            if (!IsRunning(raw))
            {
                return false;
            }
        }

        if (canonicalValue is not null)
        {
            return IsRunning(canonicalValue);
        }

        if (anyLegacyPresent)
        {
            return true;
        }

        return anyInvertedPresent ? anyInvertedActive : !FailClosed;
    }
}

/// <summary>
/// Single source of truth for GitHub Actions configuration switches loaded from
/// the embedded copy of <c>standards/components/configuration-switches/switches.json</c>.
/// </summary>
public sealed class ConfigurationSwitchCatalog
{
    public const int SupportedSchemaVersion = 1;

    private const string EmbeddedResourceName = "ClaudeCodeAccountRotation.Core.Configuration.switches.json";

    private static readonly Lazy<ConfigurationSwitchCatalog> _default = new(LoadEmbedded);

    internal ConfigurationSwitchCatalog(IReadOnlyList<ConfigurationSwitchDefinition> switches) =>
        Switches = switches;

    public static ConfigurationSwitchCatalog Default => _default.Value;

    public IReadOnlyList<ConfigurationSwitchDefinition> Switches { get; }

    public ConfigurationSwitchDefinition CostGate =>
        Switches.Single(static item => string.Equals(item.Kind, "cost-gate", StringComparison.Ordinal));

    public ConfigurationSwitchDefinition? Find(string? name) =>
        Switches.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.Ordinal));

    public static Result<ConfigurationSwitchCatalog, string> Parse(string json) =>
        ConfigurationSwitchCatalogParser.Parse(json);

    private static ConfigurationSwitchCatalog LoadEmbedded()
    {
        Assembly assembly = typeof(ConfigurationSwitchCatalog).Assembly;
        using Stream stream = assembly.GetManifestResourceStream(EmbeddedResourceName)
            ?? throw new InvalidOperationException($"Missing embedded resource '{EmbeddedResourceName}'.");
        using StreamReader reader = new(stream);
        Result<ConfigurationSwitchCatalog, string> parsed = Parse(reader.ReadToEnd());
        return parsed.IsSuccess
            ? parsed.Value
            : throw new InvalidOperationException(parsed.Error);
    }
}
