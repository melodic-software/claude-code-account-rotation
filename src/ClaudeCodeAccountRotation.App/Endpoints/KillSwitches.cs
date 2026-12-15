using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal enum KillSwitchScope
{
    Organization,
    Repository,
}

/// <summary>
/// One Actions variable surfaced by Check roles, derived from the canonical
/// <c>switches.json</c> catalog (plus active Wave 2B–3 cutover aliases).
/// </summary>
internal sealed record KillSwitch(
    string Name,
    KillSwitchScope Scope,
    Func<string?, bool> Running,
    bool Writable,
    bool RunningValue,
    string CanonicalName,
    string Kind,
    bool IsLegacyAlias = false,
    bool Inverted = false)
{
    public bool IsCostGate =>
        string.Equals(CanonicalName, KillSwitches.CostGate.Name, StringComparison.Ordinal);

    /// <summary>
    /// Whether a missing variable is shown as its own state, because the naming rule
    /// requires an explicit value.
    /// </summary>
    public bool NeedsExplicitValue =>
        string.Equals(CanonicalName, "AUTOMATION_LANES_REPO_ENABLED", StringComparison.Ordinal);

    public string PathIn(string owner) =>
        (Scope == KillSwitchScope.Organization ? "orgs/" : "repos/") + owner + "/actions/variables/" + Name;
}

/// <summary>
/// Switch definitions projected from <see cref="ConfigurationSwitchCatalog.Default"/>
/// with canonical variables ordered first and Wave 2B–3 legacy aliases after them.
/// </summary>
internal static class KillSwitches
{
    public static ConfigurationSwitchDefinition CostGate => ConfigurationSwitchCatalog.Default.CostGate;

    public static IReadOnlyList<KillSwitch> All { get; } = BuildCatalogSwitches();

    public static IEnumerable<KillSwitch> ForScope(KillSwitchScope scope) =>
        All.Where(kill => kill.Scope == scope);

    /// <summary>The writable organization switch named exactly <paramref name="name"/>, or null.</summary>
    public static KillSwitch? Writable(string? name) =>
        All.FirstOrDefault(kill => kill.Writable && kill.Scope == KillSwitchScope.Organization && string.Equals(kill.Name, name, StringComparison.Ordinal));

    private static IReadOnlyList<KillSwitch> BuildCatalogSwitches()
    {
        IReadOnlyList<ConfigurationSwitchDefinition> entries = ConfigurationSwitchCatalog.Default.Switches;
        List<KillSwitch> canonicalOrg = [];
        List<KillSwitch> legacyOrg = [];
        List<KillSwitch> canonicalRepo = [];
        List<KillSwitch> legacyRepo = [];

        foreach (ConfigurationSwitchDefinition entry in entries)
        {
            if (entry.CanExistAt(ConfigurationSwitchScope.Organization))
            {
                AddForScope(entry, KillSwitchScope.Organization, writable: true, canonicalOrg, legacyOrg);
            }

            if (entry.CanExistAt(ConfigurationSwitchScope.Repository))
            {
                AddForScope(entry, KillSwitchScope.Repository, writable: false, canonicalRepo, legacyRepo);
            }
        }

        return [.. canonicalOrg, .. legacyOrg, .. canonicalRepo, .. legacyRepo];
    }

    private static void AddForScope(
        ConfigurationSwitchDefinition entry,
        KillSwitchScope scope,
        bool writable,
        List<KillSwitch> canonicalTarget,
        List<KillSwitch> legacyTarget)
    {
        canonicalTarget.Add(new KillSwitch(
            entry.Name,
            scope,
            entry.IsRunning,
            writable,
            entry.RunningValue,
            entry.Name,
            entry.Kind));

        foreach (string alias in entry.LegacyAliases)
        {
            legacyTarget.Add(new KillSwitch(
                alias,
                scope,
                entry.IsRunning,
                writable,
                entry.RunningValue,
                entry.Name,
                entry.Kind,
                IsLegacyAlias: true,
                Inverted: false));
        }

        foreach (string invertedAlias in entry.InvertedLegacyAliases)
        {
            legacyTarget.Add(new KillSwitch(
                invertedAlias,
                scope,
                entry.IsRunningInverted,
                writable,
                !entry.RunningValue,
                entry.Name,
                entry.Kind,
                IsLegacyAlias: true,
                Inverted: true));
        }
    }
}

/// <summary>
/// One switch as read: its value (null when the variable does not exist),
/// its state, the value a toggle sends (null when read-only, missing,
/// or unreadable), or the reason it could not be read, when
/// <paramref name="State"/> is null. The state is running or stopped, not set for a
/// missing <see cref="KillSwitch.NeedsExplicitValue"/> switch, or unexpected value
/// for one that holds neither <c>true</c> nor <c>false</c>, whose toggle only stops.
/// </summary>
internal sealed record KillSwitchView(
    string Name,
    string Scope,
    string Owner,
    bool Exists,
    string? Value,
    string? State,
    bool Writable,
    string? Error,
    string? ToggleValue = null,
    string? Kind = null,
    string? LegacyAliasFor = null,
    bool Inverted = false)
{
    public static KillSwitchView Of(KillSwitch kill, string owner, Result<string?, GhApiFailure> read)
    {
        ArgumentNullException.ThrowIfNull(kill);
        string scope = kill.Scope == KillSwitchScope.Organization ? "organization" : "repository";
        string? legacyAliasFor = kill.IsLegacyAlias ? kill.CanonicalName : null;
        if (read.IsFailure)
        {
            return new KillSwitchView(
                kill.Name,
                scope,
                owner,
                false,
                null,
                null,
                kill.Writable,
                read.Error.Message,
                ToggleValue: null,
                kill.Kind,
                legacyAliasFor,
                kill.Inverted);
        }

        bool running = kill.Running(read.Value);
        bool unexpected = read.Value is not (null or "true" or "false");
        string? toggleValue = kill.Writable && kill.Scope == KillSwitchScope.Organization && read.Value is not null
            ? (running || unexpected ? !kill.RunningValue : kill.RunningValue) ? "true" : "false"
            : null;
        return new KillSwitchView(
            kill.Name,
            scope,
            owner,
            read.Value is not null,
            read.Value,
            read.Value is null && kill.NeedsExplicitValue ? "not set"
                : unexpected ? "unexpected value"
                : running ? "running" : "stopped",
            kill.Writable,
            null,
            toggleValue,
            kill.Kind,
            legacyAliasFor,
            kill.Inverted);
    }
}
