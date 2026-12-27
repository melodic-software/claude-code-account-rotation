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

internal sealed record KillSwitch(
    string Name,
    KillSwitchScope Scope,
    Func<string?, bool> Running,
    bool Writable,
    bool RunningValue,
    string Kind,
    bool NeedsExplicitValue = false)
{
    public bool IsCostGate =>
        string.Equals(Name, KillSwitches.CostGate.Name, StringComparison.Ordinal);

    public GitHubScopeTarget TargetIn(string owner) => Scope switch
    {
        KillSwitchScope.Organization => GitHubScopeTarget.Organization(owner),
        KillSwitchScope.Enterprise => GitHubScopeTarget.Enterprise(owner),
        KillSwitchScope.Repository => GitHubScopeTarget.Repository(owner),
        _ => throw new InvalidOperationException("Unknown kill switch scope: " + Scope),
    };

    public string PathIn(string owner) => ActionsScopePath.Variable(TargetIn(owner), Name);
}

internal static class KillSwitches
{
    public static ConfigurationSwitchDefinition CostGate => ConfigurationSwitchCatalog.Default.CostGate;

    public static IReadOnlyList<KillSwitch> All { get; } = BuildFrom(ConfigurationSwitchCatalog.Default);

    public static IEnumerable<KillSwitch> ForScope(KillSwitchScope scope) =>
        All.Where(kill => kill.Scope == scope);

    public static KillSwitch? Writable(string? name) =>
        All.FirstOrDefault(kill => kill.Writable && kill.Scope == KillSwitchScope.Organization && string.Equals(kill.Name, name, StringComparison.Ordinal));

    internal static IReadOnlyList<KillSwitch> BuildFrom(ConfigurationSwitchCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        List<KillSwitch> organization = [];
        List<KillSwitch> repository = [];

        foreach (ConfigurationSwitchDefinition entry in catalog.Switches)
        {
            if (entry.CanExistAt(ConfigurationSwitchScope.Organization))
            {
                organization.Add(Create(entry, ConfigurationSwitchScope.Organization, KillSwitchScope.Organization, writable: true));
            }

            if (entry.CanExistAt(ConfigurationSwitchScope.Repository))
            {
                repository.Add(Create(entry, ConfigurationSwitchScope.Repository, KillSwitchScope.Repository, writable: false));
            }
        }

        return [.. organization, .. repository];
    }

    private static KillSwitch Create(
        ConfigurationSwitchDefinition entry,
        ConfigurationSwitchScope catalogScope,
        KillSwitchScope scope,
        bool writable) =>
        new(
            entry.Name,
            scope,
            entry.IsRunning,
            writable,
            entry.RunningValue,
            entry.Kind,
            entry.RequiresExplicitValueAt(catalogScope));
}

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
        string scope = ScopeLabel(kill);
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

        return new KillSwitchView(
            kill.Name,
            scope,
            owner,
            read.Value is not null,
            read.Value,
            StatusOf(kill, read.Value),
            kill.Writable,
            null,
            ToggleValueOf(kill, read.Value),
            kill.Kind);
    }

    private static string ScopeLabel(KillSwitch kill) => kill.Scope switch
    {
        KillSwitchScope.Organization => "organization",
        KillSwitchScope.Enterprise => "enterprise",
        KillSwitchScope.Repository => "repository",
        _ => throw new ArgumentOutOfRangeException(nameof(kill), kill.Scope, "Unknown kill switch scope."),
    };

    private static bool IsUnexpected(string? value) => value is not (null or "true" or "false");

    private static string? ToggleValueOf(KillSwitch kill, string? value)
    {
        if (!kill.Writable || kill.Scope != KillSwitchScope.Organization || value is null)
        {
            return null;
        }

        bool stops = kill.Running(value) || IsUnexpected(value);
        return stops != kill.RunningValue ? "true" : "false";
    }

    private static string StatusOf(KillSwitch kill, string? value)
    {
        if (value is null && kill.NeedsExplicitValue)
        {
            return "not set";
        }

        if (IsUnexpected(value))
        {
            return "unexpected value";
        }

        return kill.Running(value) ? "running" : "stopped";
    }
}
