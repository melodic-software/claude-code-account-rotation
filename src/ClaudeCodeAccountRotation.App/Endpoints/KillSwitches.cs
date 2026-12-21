using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal enum KillSwitchScope
{
    Organization,
    Enterprise,
    Repository,
}

/// <summary>
/// One Actions variable surfaced by Check roles, derived from the canonical
/// <c>switches.json</c> catalog.
/// </summary>
internal sealed record KillSwitch(
    string Name,
    KillSwitchScope Scope,
    Func<string?, bool> Running,
    bool Writable,
    bool RunningValue,
    string Kind)
{
    public bool IsCostGate =>
        string.Equals(Name, KillSwitches.CostGate.Name, StringComparison.Ordinal);

    /// <summary>
    /// Whether a missing variable is shown as its own state, because the naming rule
    /// requires an explicit value.
    /// </summary>
    public bool NeedsExplicitValue =>
        string.Equals(Name, "AUTOMATION_LANES_REPO_ENABLED", StringComparison.Ordinal);

    public GitHubScopeTarget TargetIn(string owner) => Scope switch
    {
        KillSwitchScope.Organization => GitHubScopeTarget.Organization(owner),
        KillSwitchScope.Enterprise => GitHubScopeTarget.Enterprise(owner),
        KillSwitchScope.Repository => GitHubScopeTarget.Repository(owner),
        _ => throw new InvalidOperationException("Unknown kill switch scope: " + Scope),
    };

    public string PathIn(string owner) => ActionsScopePath.Variable(TargetIn(owner), Name);
}

/// <summary>
/// Canonical switch definitions projected from <see cref="ConfigurationSwitchCatalog.Default"/>.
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
        List<KillSwitch> organization = [];
        List<KillSwitch> repository = [];

        foreach (ConfigurationSwitchDefinition entry in entries)
        {
            if (entry.CanExistAt(ConfigurationSwitchScope.Organization))
            {
                organization.Add(Create(entry, KillSwitchScope.Organization, writable: true));
            }

            if (entry.CanExistAt(ConfigurationSwitchScope.Repository))
            {
                repository.Add(Create(entry, KillSwitchScope.Repository, writable: false));
            }
        }

        return [.. organization, .. repository];
    }

    private static KillSwitch Create(ConfigurationSwitchDefinition entry, KillSwitchScope scope, bool writable) =>
        new(entry.Name, scope, entry.IsRunning, writable, entry.RunningValue, entry.Kind);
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
    string? Kind = null)
{
    public static KillSwitchView Of(KillSwitch kill, string owner, Result<string?, GhApiFailure> read)
    {
        ArgumentNullException.ThrowIfNull(kill);
        string scope = kill.Scope switch
        {
            KillSwitchScope.Organization => "organization",
            KillSwitchScope.Enterprise => "enterprise",
            KillSwitchScope.Repository => "repository",
            _ => throw new ArgumentOutOfRangeException(nameof(kill), kill.Scope, "Unknown kill switch scope."),
        };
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
                kill.Kind);
        }

        bool running = kill.Running(read.Value);
        bool unexpected = read.Value is not (null or "true" or "false");
        string? toggleValue = null;
        if (kill.Writable && kill.Scope == KillSwitchScope.Organization && read.Value is not null)
        {
            bool nextValue = running || unexpected ? !kill.RunningValue : kill.RunningValue;
            toggleValue = nextValue ? "true" : "false";
        }

        string status;
        if (read.Value is null && kill.NeedsExplicitValue)
        {
            status = "not set";
        }
        else if (unexpected)
        {
            status = "unexpected value";
        }
        else
        {
            status = running ? "running" : "stopped";
        }

        return new KillSwitchView(
            kill.Name,
            scope,
            owner,
            read.Value is not null,
            read.Value,
            status,
            kill.Writable,
            null,
            toggleValue,
            kill.Kind);
    }
}
