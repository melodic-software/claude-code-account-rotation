using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ClaudeCodeAccountRotation.Core.Configuration;

internal static partial class ConfigurationSwitchCatalogParser
{
    private static readonly HashSet<string> _rootProperties = new(StringComparer.Ordinal)
    {
        "$schema",
        "schemaVersion",
        "switches",
    };

    private static readonly HashSet<string> _entryProperties = new(StringComparer.Ordinal)
    {
        "name",
        "scope",
        "overrideScopes",
        "kind",
        "polarity",
        "failClosed",
        "unsetState",
        "activationValue",
        "legacyAliases",
        "invertedLegacyAliases",
        "description",
    };

    private static readonly HashSet<string> _allowedKinds = new(StringComparer.Ordinal)
    {
        "safety-brake",
        "cost-gate",
        "capability-opt-in",
        "stage-opt-out",
        "circuit-breaker",
    };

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
        HashSet<string> allNames = new(StringComparer.Ordinal);
        foreach (JsonNode? item in items)
        {
            Result<ConfigurationSwitchDefinition, string> parsed = ParseEntry(item);
            if (parsed.IsFailure)
            {
                return Failure(parsed.Error);
            }

            ConfigurationSwitchDefinition entry = parsed.Value;
            foreach (string claimedName in new[] { entry.Name }.Concat(entry.LegacyAliases).Concat(entry.InvertedLegacyAliases))
            {
                if (!allNames.Add(claimedName))
                {
                    return Failure("declares switch or alias name " + claimedName + " more than once");
                }
            }

            definitions.Add(entry);
        }

        return Result<ConfigurationSwitchCatalog, string>.Success(new ConfigurationSwitchCatalog(definitions));
    }

    private static Result<ConfigurationSwitchDefinition, string> ParseEntry(JsonNode? node)
    {
        if (node is not JsonObject item)
        {
            return Result<ConfigurationSwitchDefinition, string>.Failure("has a switch entry that is not an object");
        }

        string? extraProperty = item.Select(static pair => pair.Key).FirstOrDefault(key => !_entryProperties.Contains(key));
        if (extraProperty is not null)
        {
            return Result<ConfigurationSwitchDefinition, string>.Failure("has an unknown switch property " + extraProperty);
        }

        string? name = Text(item, "name");
        if (name is null || !SwitchNamePattern().IsMatch(name))
        {
            return Result<ConfigurationSwitchDefinition, string>.Failure("has an invalid switch name " + (name ?? "<missing>"));
        }

        if (ParseScope(Text(item, "scope")) is not ConfigurationSwitchScope scope)
        {
            return Result<ConfigurationSwitchDefinition, string>.Failure("gives " + name + " an invalid scope");
        }

        Result<IReadOnlyList<ConfigurationSwitchScope>, string> overrideScopes = ParseOverrideScopes(item, name, scope);
        if (overrideScopes.IsFailure)
        {
            return Result<ConfigurationSwitchDefinition, string>.Failure(overrideScopes.Error);
        }

        string? kind = Text(item, "kind");
        if (kind is null || !_allowedKinds.Contains(kind))
        {
            return Result<ConfigurationSwitchDefinition, string>.Failure("gives " + name + " an invalid kind");
        }

        if (scope == ConfigurationSwitchScope.Organization
            && (string.Equals(kind, "cost-gate", StringComparison.Ordinal) || string.Equals(kind, "safety-brake", StringComparison.Ordinal))
            && overrideScopes.Value.Count > 0)
        {
            return Result<ConfigurationSwitchDefinition, string>.Failure("forbids overrideScopes on organization " + kind + " switch " + name);
        }

        if (ParsePolarity(Text(item, "polarity")) is not ConfigurationSwitchPolarity polarity)
        {
            return Result<ConfigurationSwitchDefinition, string>.Failure("gives " + name + " an invalid polarity");
        }

        if (item["failClosed"] is not JsonValue failClosedValue || !failClosedValue.TryGetValue(out bool failClosed))
        {
            return Result<ConfigurationSwitchDefinition, string>.Failure("gives " + name + " a non-boolean failClosed");
        }

        if (Text(item, "unsetState") is not string unsetState
            || (!string.Equals(unsetState, "enabled", StringComparison.Ordinal) && !string.Equals(unsetState, "disabled", StringComparison.Ordinal)))
        {
            return Result<ConfigurationSwitchDefinition, string>.Failure("gives " + name + " an invalid unsetState");
        }

        if (Text(item, "activationValue") is not string activationValue || !string.Equals(activationValue, "true", StringComparison.Ordinal))
        {
            return Result<ConfigurationSwitchDefinition, string>.Failure("gives " + name + " an activationValue other than true");
        }

        string? description = Text(item, "description");
        if (string.IsNullOrWhiteSpace(description))
        {
            return Result<ConfigurationSwitchDefinition, string>.Failure("gives " + name + " an empty description");
        }

        Result<IReadOnlyList<string>, string> legacyAliases = ParseAliases(item, "legacyAliases", name);
        if (legacyAliases.IsFailure)
        {
            return Result<ConfigurationSwitchDefinition, string>.Failure(legacyAliases.Error);
        }

        Result<IReadOnlyList<string>, string> invertedLegacyAliases = ParseAliases(item, "invertedLegacyAliases", name);
        if (invertedLegacyAliases.IsFailure)
        {
            return Result<ConfigurationSwitchDefinition, string>.Failure(invertedLegacyAliases.Error);
        }

        string? polarityError = ValidatePolarityInvariants(name, polarity, failClosed, unsetState, legacyAliases.Value, invertedLegacyAliases.Value);
        if (polarityError is not null)
        {
            return Result<ConfigurationSwitchDefinition, string>.Failure(polarityError);
        }

        return Result<ConfigurationSwitchDefinition, string>.Success(new ConfigurationSwitchDefinition(
            name,
            scope,
            overrideScopes.Value,
            kind,
            polarity,
            failClosed,
            unsetState,
            activationValue,
            legacyAliases.Value,
            invertedLegacyAliases.Value,
            description));
    }

    private static string? ValidatePolarityInvariants(
        string name,
        ConfigurationSwitchPolarity polarity,
        bool failClosed,
        string unsetState,
        IReadOnlyList<string> legacyAliases,
        IReadOnlyList<string> invertedLegacyAliases)
    {
        bool enabledSuffix = name.EndsWith("_ENABLED", StringComparison.Ordinal);
        ConfigurationSwitchPolarity expectedPolarity = enabledSuffix ? ConfigurationSwitchPolarity.Enabled : ConfigurationSwitchPolarity.Disabled;
        bool expectedFailClosed = enabledSuffix;
        string expectedUnset = enabledSuffix ? "disabled" : "enabled";
        string expectedLegacySuffix = enabledSuffix ? "_ENABLED" : "_DISABLED";
        string expectedInvertedSuffix = enabledSuffix ? "_DISABLED" : "_ENABLED";

        if (polarity != expectedPolarity || failClosed != expectedFailClosed || !string.Equals(unsetState, expectedUnset, StringComparison.Ordinal))
        {
            return name + " violates suffix polarity, failClosed, or unsetState invariants";
        }

        if (legacyAliases.Any(alias => !alias.EndsWith(expectedLegacySuffix, StringComparison.Ordinal)))
        {
            return name + " has a legacyAliases entry without matching suffix " + expectedLegacySuffix;
        }

        return invertedLegacyAliases.Any(alias => !alias.EndsWith(expectedInvertedSuffix, StringComparison.Ordinal))
            ? name + " has an invertedLegacyAliases entry without inverted suffix " + expectedInvertedSuffix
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
            string? text = element is JsonValue value && value.TryGetValue(out string? s) ? s : null;
            if (ParseScope(text) is not ConfigurationSwitchScope parsed || parsed == primaryScope || scopes.Contains(parsed))
            {
                return Result<IReadOnlyList<ConfigurationSwitchScope>, string>.Failure("gives " + switchName + " an invalid overrideScopes entry");
            }

            scopes.Add(parsed);
        }

        return Result<IReadOnlyList<ConfigurationSwitchScope>, string>.Success(scopes);
    }

    private static Result<IReadOnlyList<string>, string> ParseAliases(JsonObject item, string propertyName, string switchName)
    {
        if (!item.TryGetPropertyValue(propertyName, out JsonNode? raw))
        {
            return Result<IReadOnlyList<string>, string>.Success([]);
        }

        if (raw is not JsonArray list || list.Count == 0)
        {
            return Result<IReadOnlyList<string>, string>.Failure("gives " + switchName + " an empty or non-array " + propertyName);
        }

        List<string> aliases = [];
        foreach (JsonNode? element in list)
        {
            string? text = element is JsonValue value && value.TryGetValue(out string? s) ? s : null;
            if (text is null || !SwitchNamePattern().IsMatch(text) || aliases.Contains(text, StringComparer.Ordinal))
            {
                return Result<IReadOnlyList<string>, string>.Failure("gives " + switchName + " an invalid " + propertyName + " entry");
            }

            aliases.Add(text);
        }

        return Result<IReadOnlyList<string>, string>.Success(aliases);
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

    private static string? Text(JsonObject item, string key) =>
        item[key] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static Result<ConfigurationSwitchCatalog, string> Failure(string why) =>
        Result<ConfigurationSwitchCatalog, string>.Failure("the switch catalog " + why);

    [GeneratedRegex("^[A-Z][A-Z0-9_]*_(?:ENABLED|DISABLED)$", RegexOptions.CultureInvariant)]
    private static partial Regex SwitchNamePattern();
}
