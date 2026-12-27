using System.Reflection;

namespace ClaudeCodeAccountRotation.Core.Configuration;

public enum ConfigurationSwitchScope
{
    Organization,
    Repository,
}

public enum ConfigurationSwitchPolarity
{
    Enabled,
    Disabled,
}

public sealed record ConfigurationSwitchDefinition(
    string Name,
    ConfigurationSwitchScope Scope,
    IReadOnlyList<ConfigurationSwitchScope> OverrideScopes,
    string Kind,
    ConfigurationSwitchPolarity Polarity,
    bool FailClosed,
    string UnsetState,
    string ActivationValue,
    string Description)
{
    public bool RunningValue => Polarity == ConfigurationSwitchPolarity.Enabled;

    public string StoppedValueText => RunningValue ? "false" : "true";

    public string RunningValueText => RunningValue ? "true" : "false";

    public bool CanExistAt(ConfigurationSwitchScope scope) =>
        Scope == scope || OverrideScopes.Contains(scope);

    public bool RequiresExplicitValueAt(ConfigurationSwitchScope scope) =>
        scope == ConfigurationSwitchScope.Repository
        && FailClosed
        && string.Equals(UnsetState, "disabled", StringComparison.Ordinal);

    public bool IsRunning(string? value)
    {
        bool active = string.Equals(value, ActivationValue, StringComparison.Ordinal);
        return Polarity == ConfigurationSwitchPolarity.Enabled ? active : !active;
    }
}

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
