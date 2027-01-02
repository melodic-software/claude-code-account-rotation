using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ClaudeCodeAccountRotation.Core.Configuration;

internal static partial class ConfigurationSwitchCatalogParser
{
    private static readonly HashSet<string> _rootProperties =
    [
        with(StringComparer.Ordinal),
        "$schema",
        "schemaVersion",
        "switches",
    ];

    private static readonly HashSet<string> _ignoredSyncedEntryProperties =
    [
        with(StringComparer.Ordinal),
        "legacyAliases",
        "invertedLegacyAliases",
    ];

    private static readonly HashSet<string> _entryProperties = new(
    [
        "name",
        "scope",
        "overrideScopes",
        "kind",
        "polarity",
        "failClosed",
        "unsetState",
        "activationValue",
        "description",
        .. _ignoredSyncedEntryProperties,
    ],
    StringComparer.Ordinal);

    private static readonly HashSet<string> _allowedKinds =
    [
        with(StringComparer.Ordinal),
        "safety-brake",
        "cost-gate",
        "capability-opt-in",
        "stage-opt-out",
        "kill-switch",
    ];

    public static Result<ConfigurationSwitchCatalog, string> Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException exception)
        {
            return Failure("is not JSON: " + exception.Message);
        }

        if (root is null)
        {
            return Failure("is not a JSON object");
        }

        string? extraRoot = root.Select(static pair => pair.Key).FirstOrDefault(key => !_rootProperties.Contains(key));
        if (extraRoot is not null)
        {
            return Failure("contains an unknown property " + extraRoot);
        }

        if (root["schemaVersion"] is not JsonValue versionNode
            || !versionNode.TryGetValue(out int schemaVersion)
            || schemaVersion != ConfigurationSwitchCatalog.SupportedSchemaVersion)
        {
            return Failure("must have schemaVersion " + ConfigurationSwitchCatalog.SupportedSchemaVersion);
        }

        if (root["switches"] is not JsonArray items || items.Count == 0)
        {
            return Failure("must have a non-empty switches list");
        }

        List<ConfigurationSwitchDefinition> definitions = [];
        HashSet<string> allNames = [with(StringComparer.Ordinal)];
        foreach (JsonNode? item in items)
        {
            Result<ConfigurationSwitchDefinition, string> parsed = ParseEntry(item);
            if (parsed.IsFailure)
            {
                return Failure(parsed.Error);
            }

            ConfigurationSwitchDefinition entry = parsed.Value;
            if (!allNames.Add(entry.Name))
            {
                return Failure("declares switch name " + entry.Name + " more than once");
            }

            definitions.Add(entry);
        }

        return Result<ConfigurationSwitchCatalog, string>.Success(new ConfigurationSwitchCatalog(definitions));
    }

    private static Result<ConfigurationSwitchDefinition, string> ParseEntry(JsonNode? node)
    {
        if (node is not JsonObject item)
        {
            return EntryFailure("has a switch entry that is not an object");
        }

        string? extraProperty = item.Select(static pair => pair.Key).FirstOrDefault(key => !_entryProperties.Contains(key));
        if (extraProperty is not null)
        {
            return EntryFailure("has an unknown switch property " + extraProperty);
        }

        string? name = Text(item, "name");
        if (name is null || !SwitchNamePattern().IsMatch(name))
        {
            return EntryFailure("has an invalid switch name " + (name ?? "<missing>"));
        }

        if (ParseScope(Text(item, "scope")) is not ConfigurationSwitchScope scope)
        {
            return EntryFailure("gives " + name + " an invalid scope");
        }

        Result<IReadOnlyList<ConfigurationSwitchScope>, string> overrideScopes = ParseOverrideScopes(item, name, scope);
        if (overrideScopes.IsFailure)
        {
            return EntryFailure(overrideScopes.Error);
        }

        string? kind = Text(item, "kind");
        if (kind is null || !_allowedKinds.Contains(kind))
        {
            return EntryFailure("gives " + name + " an invalid kind");
        }

        if (overrideScopes.Value.Count > 0 && ForbidsOverrides(scope, kind))
        {
            return EntryFailure("forbids overrideScopes on organization " + kind + " switch " + name);
        }

        Result<UnsetBehavior, string> behavior = ParseUnsetBehavior(item, name);
        if (behavior.IsFailure)
        {
            return EntryFailure(behavior.Error);
        }

        if (Text(item, "activationValue") is not string activationValue || !string.Equals(activationValue, "true", StringComparison.Ordinal))
        {
            return EntryFailure("gives " + name + " an activationValue other than true");
        }

        string? description = Text(item, "description");
        if (string.IsNullOrWhiteSpace(description))
        {
            return EntryFailure("gives " + name + " an empty description");
        }

        string? polarityError = ValidatePolarityInvariants(name, behavior.Value.Polarity, behavior.Value.FailClosed, behavior.Value.UnsetState);
        if (polarityError is not null)
        {
            return EntryFailure(polarityError);
        }

        return Result<ConfigurationSwitchDefinition, string>.Success(new ConfigurationSwitchDefinition(
            name,
            scope,
            overrideScopes.Value,
            kind,
            behavior.Value.Polarity,
            behavior.Value.FailClosed,
            behavior.Value.UnsetState,
            activationValue,
            description));
    }

    private static bool ForbidsOverrides(ConfigurationSwitchScope scope, string kind) =>
        scope == ConfigurationSwitchScope.Organization && kind is "cost-gate" or "safety-brake";

    private static Result<UnsetBehavior, string> ParseUnsetBehavior(JsonObject item, string name)
    {
        if (ParsePolarity(Text(item, "polarity")) is not ConfigurationSwitchPolarity polarity)
        {
            return Result<UnsetBehavior, string>.Failure("gives " + name + " an invalid polarity");
        }

        if (item["failClosed"] is not JsonValue failClosedValue || !failClosedValue.TryGetValue(out bool failClosed))
        {
            return Result<UnsetBehavior, string>.Failure("gives " + name + " a non-boolean failClosed");
        }

        if (Text(item, "unsetState") is not string unsetState || unsetState is not ("enabled" or "disabled"))
        {
            return Result<UnsetBehavior, string>.Failure("gives " + name + " an invalid unsetState");
        }

        return Result<UnsetBehavior, string>.Success(new UnsetBehavior(polarity, failClosed, unsetState));
    }

    private static string? ValidatePolarityInvariants(
        string name,
        ConfigurationSwitchPolarity polarity,
        bool failClosed,
        string unsetState)
    {
        bool enabledSuffix = name.EndsWith("_ENABLED", StringComparison.Ordinal);
        ConfigurationSwitchPolarity expectedPolarity = enabledSuffix ? ConfigurationSwitchPolarity.Enabled : ConfigurationSwitchPolarity.Disabled;
        bool expectedFailClosed = enabledSuffix;
        string expectedUnset = enabledSuffix ? "disabled" : "enabled";

        return polarity != expectedPolarity || failClosed != expectedFailClosed || !string.Equals(unsetState, expectedUnset, StringComparison.Ordinal)
            ? name + " violates suffix polarity, failClosed, or unsetState invariants"
            : null;
    }

    private static Result<IReadOnlyList<ConfigurationSwitchScope>, string> ParseOverrideScopes(
        JsonObject item,
        string switchName,
        ConfigurationSwitchScope primaryScope)
    {
        if (!item.TryGetPropertyValue("overrideScopes", out JsonNode? raw))
        {
            return Result<IReadOnlyList<ConfigurationSwitchScope>, string>.Success([]);
        }

        if (raw is not JsonArray list || list.Count == 0)
        {
            return Result<IReadOnlyList<ConfigurationSwitchScope>, string>.Failure("gives " + switchName + " an empty or non-array overrideScopes");
        }

        List<ConfigurationSwitchScope> scopes = [];
        foreach (JsonNode? element in list)
        {
            if (ParseScope(JsonText.Read(element)) is not ConfigurationSwitchScope parsed || parsed == primaryScope || scopes.Contains(parsed))
            {
                return Result<IReadOnlyList<ConfigurationSwitchScope>, string>.Failure("gives " + switchName + " an invalid overrideScopes entry");
            }

            scopes.Add(parsed);
        }

        return Result<IReadOnlyList<ConfigurationSwitchScope>, string>.Success(scopes);
    }

    private static ConfigurationSwitchScope? ParseScope(string? value) => value switch
    {
        "organization" => ConfigurationSwitchScope.Organization,
        "repository" => ConfigurationSwitchScope.Repository,
        _ => null,
    };

    private static ConfigurationSwitchPolarity? ParsePolarity(string? value) => value switch
    {
        "enabled" => ConfigurationSwitchPolarity.Enabled,
        "disabled" => ConfigurationSwitchPolarity.Disabled,
        _ => null,
    };

    private static string? Text(JsonObject item, string key) => JsonText.Read(item[key]);

    private static Result<ConfigurationSwitchDefinition, string> EntryFailure(string why) =>
        Result<ConfigurationSwitchDefinition, string>.Failure(why);

    private static Result<ConfigurationSwitchCatalog, string> Failure(string why) =>
        Result<ConfigurationSwitchCatalog, string>.Failure("the switch catalog " + why);

    [GeneratedRegex("^[A-Z][A-Z0-9_]*_(?:ENABLED|DISABLED)$", RegexOptions.CultureInvariant)]
    private static partial Regex SwitchNamePattern();

    private sealed record UnsetBehavior(ConfigurationSwitchPolarity Polarity, bool FailClosed, string UnsetState);
}
