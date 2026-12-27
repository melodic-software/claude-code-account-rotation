using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Sandbox;

internal sealed record SandboxUsageWindowScenario(
    string Kind,
    double Percent,
    DateTimeOffset? ResetsAt,
    string? Severity = null,
    string? ScopeDisplayName = null,
    bool IsActive = true);

internal sealed record SandboxCiRoleScenario(
    string Prefix,
    string Organization,
    bool Keyed,
    DateOnly? TokenSetOn,
    DateTimeOffset? TokenSetAt,
    DateOnly? KeySetOn,
    DateTimeOffset? KeySetAt,
    string? TokenSecretOverride = null);

internal sealed record SandboxAccountScenario(
    string Email,
    string? Alias,
    bool IsLive,
    bool HasCredentials,
    string? Browser,
    string? BrowserProfileDirectory,
    bool Paused,
    IReadOnlyList<SandboxUsageWindowScenario> UsageWindows,
    IReadOnlyList<SandboxCiRoleScenario> CiRoles,
    bool HasConsoleApiKey = false,
    bool HasCiToken = false,
    bool CostSettingsConfirmed = false,
    int? ApiCreditResetDay = null,
    IReadOnlyList<string>? SecondaryHolders = null);

internal sealed record SandboxKillSwitchScenario(
    string Organization,
    string Name,
    string Value,
    string Visibility = "all");

internal sealed record SandboxRepoOverrideScenario(
    string Repository,
    string Name,
    string Value);

internal sealed record SandboxOrgSecretScenario(
    string Organization,
    string Name,
    string Visibility,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<string>? SelectedRepositories = null);

internal sealed record SandboxLaneHistoryScenario(
    DateTimeOffset At,
    string Prefix,
    string Organization,
    string Half,
    string? Account,
    string? Previous,
    string Via);

internal sealed record SandboxBrowserProfileScenario(
    string Browser,
    string Directory,
    string Name,
    string? SignedInAs);

internal sealed record SandboxFaultState(
    bool UsageRateLimited = false,
    bool GhRateLimited = false,
    string? UsageErrorDetail = null)
{
    public GhApiFailure? GhFailure() =>
        GhRateLimited ? new GhApiFailure(GhApiReader.RateLimitMessage, RateLimited: true, Status: 429) : null;

    public string? UsageFailureDetail() =>
        UsageRateLimited ? UsageErrorDetail ?? "sandbox injected HTTP 429 rate limit" : null;

    public UsageReadFailure? UsageFailure() =>
        UsageFailureDetail() is string detail
            ? new UsageReadFailure(UsageReadFailureKind.RateLimited, detail, TimeSpan.FromSeconds(60))
            : null;
}

internal sealed record SandboxScenario(
    int Version,
    string Organization,
    string MachineId,
    string MachineLabel,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<string> LaneRepositories,
    IReadOnlyList<SandboxAccountScenario> Accounts,
    IReadOnlyList<SandboxKillSwitchScenario> OrgKillSwitches,
    IReadOnlyList<SandboxRepoOverrideScenario> RepoOverrides,
    IReadOnlyList<SandboxOrgSecretScenario> OrgSecrets,
    JsonObject LaneCatalog,
    IReadOnlyList<SandboxLaneHistoryScenario> LaneHistory,
    IReadOnlyList<SandboxBrowserProfileScenario> BrowserProfiles,
    SandboxFaultState Faults)
{
    public const int CurrentVersion = 1;
    public const string DefaultOrganization = "sandbox-org";
    public const string DefaultMachineId = "sandbox-host";
    public const string DefaultMachineLabel = "Sandbox Host";

    public static IReadOnlyList<string> DefaultLaneRepositories(string organization = DefaultOrganization) =>
        [organization + "/app-service", organization + "/infra-ops"];

    public static List<SandboxKillSwitchScenario> DefaultOrgKillSwitches(
        string organization,
        ConfigurationSwitchCatalog? switchCatalog = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(organization);
        ConfigurationSwitchCatalog catalog = switchCatalog ?? ConfigurationSwitchCatalog.Default;
        return
        [
            .. catalog.Switches
                .Where(static entry => entry.CanExistAt(ConfigurationSwitchScope.Organization))
                .Select(entry => new SandboxKillSwitchScenario(organization, entry.Name, DefaultSwitchValueFor(entry))),
        ];
    }

    public static List<SandboxRepoOverrideScenario> DefaultRepoOverrides(
        IReadOnlyList<string> repositories,
        ConfigurationSwitchCatalog? switchCatalog = null)
    {
        ArgumentNullException.ThrowIfNull(repositories);
        ConfigurationSwitchCatalog catalog = switchCatalog ?? ConfigurationSwitchCatalog.Default;
        List<SandboxRepoOverrideScenario> overrides = [];
        if (repositories.Count == 0)
        {
            return overrides;
        }

        foreach (ConfigurationSwitchDefinition entry in catalog.Switches)
        {
            if (entry.Scope == ConfigurationSwitchScope.Repository && entry.FailClosed)
            {
                overrides.Add(new SandboxRepoOverrideScenario(
                    repositories[0],
                    entry.Name,
                    DefaultSwitchValueFor(entry)));
            }
        }

        if (repositories.Count > 1)
        {
            ConfigurationSwitchDefinition? firstStageOptOut = catalog.Switches.FirstOrDefault(
                static entry => entry.Scope == ConfigurationSwitchScope.Repository && !entry.FailClosed);
            if (firstStageOptOut is not null)
            {
                overrides.Add(new SandboxRepoOverrideScenario(
                    repositories[1],
                    firstStageOptOut.Name,
                    firstStageOptOut.StoppedValueText));
            }
        }

        return overrides;
    }

    private static string DefaultSwitchValueFor(ConfigurationSwitchDefinition entry) =>
        entry.Kind is "cost-gate" or "capability-opt-in"
            ? entry.StoppedValueText
            : entry.RunningValueText;

    public static SandboxScenario CreateDefault(DateTimeOffset? now = null, ConfigurationSwitchCatalog? switchCatalog = null)
    {
        DateTimeOffset reference = now ?? TimeProvider.System.GetUtcNow();
        var today = DateOnly.FromDateTime(reference.UtcDateTime);
        string org = DefaultOrganization;
        IReadOnlyList<string> repos = DefaultLaneRepositories(org);

        LaneRoleSpec[] roleSpecs =
        [
            new("INTAKE", true, "intake", "intake-triage.yml"),
            new("PR_UNBLOCK", true, "pr-pipeline", "pr-unblock.yml"),
            new("PR_VERIFY", true, "pr-pipeline", "pr-verify.yml"),
            new("AUTOMATIONS", true, "maintenance", "maintenance-audit.yml"),
            new("REVIEWS", false, "review", "pr-review-hosted.yml"),
            new("REVIEWS_SECURITY", false, "review", "pr-review-security-hosted.yml"),
        ];

        List<SandboxCiRoleScenario> ciHolderRoles =
        [
            .. roleSpecs.Select((spec, idx) => new SandboxCiRoleScenario(
                spec.Prefix,
                org,
                spec.Keyed,
                TokenSetOn: today.AddDays(-5 - idx),
                TokenSetAt: reference.AddDays(-5 - idx),
                KeySetOn: spec.Keyed ? today.AddDays(-5 - idx) : null,
                KeySetAt: spec.Keyed ? reference.AddDays(-5 - idx) : null)),
        ];

        List<SandboxAccountScenario> accounts =
        [
            new(
                Email: "burn-one@sandbox.test",
                Alias: "burn-one",
                IsLive: false,
                HasCredentials: true,
                Browser: "chrome",
                BrowserProfileDirectory: "Profile 2",
                Paused: false,
                UsageWindows:
                [
                    new("session", 0, reference.AddHours(4), "ok"),
                    new("weekly_all", 0, reference.AddHours(20), "ok"),
                    new("weekly_scoped", 0, reference.AddHours(20), "ok", "Sonnet"),
                ],
                CiRoles: [],
                HasConsoleApiKey: true,
                HasCiToken: true,
                CostSettingsConfirmed: true,
                ApiCreditResetDay: 1),
            new(
                Email: "burn-two@sandbox.test",
                Alias: "burn-two",
                IsLive: false,
                HasCredentials: true,
                Browser: "chrome",
                BrowserProfileDirectory: "Profile 3",
                Paused: false,
                UsageWindows:
                [
                    new("session", 0, reference.AddHours(5), "ok"),
                    new("weekly_all", 0, reference.AddHours(28), "ok"),
                    new("weekly_scoped", 0, reference.AddHours(28), "ok", "Sonnet"),
                ],
                CiRoles: [],
                HasConsoleApiKey: true,
                HasCiToken: true,
                CostSettingsConfirmed: true,
                ApiCreditResetDay: 5),
            new(
                Email: "live-desktop@sandbox.test",
                Alias: "live-desktop",
                IsLive: true,
                HasCredentials: true,
                Browser: "chrome",
                BrowserProfileDirectory: "Default",
                Paused: false,
                UsageWindows:
                [
                    new("session", 18, reference.AddHours(3), "ok"),
                    new("weekly_all", 23, reference.AddHours(96), "ok"),
                    new("weekly_scoped", 14, reference.AddHours(96), "ok", "Sonnet"),
                ],
                CiRoles: [],
                HasConsoleApiKey: false,
                HasCiToken: false,
                CostSettingsConfirmed: false,
                ApiCreditResetDay: null,
                SecondaryHolders: ["wsl"]),
            new(
                Email: "ci-holder@sandbox.test",
                Alias: "ci-holder",
                IsLive: false,
                HasCredentials: true,
                Browser: "chrome",
                BrowserProfileDirectory: "Profile 4",
                Paused: false,
                UsageWindows:
                [
                    new("session", 62, reference.AddHours(2), "warning"),
                    new("weekly_all", 90, reference.AddHours(112), "critical"),
                    new("weekly_scoped", 78, reference.AddHours(112), "warning", "Sonnet"),
                ],
                CiRoles: ciHolderRoles,
                HasConsoleApiKey: true,
                HasCiToken: true,
                CostSettingsConfirmed: true,
                ApiCreditResetDay: 12),
            new(
                Email: "shared-prof-a@sandbox.test",
                Alias: "shared-prof-a",
                IsLive: false,
                HasCredentials: true,
                Browser: "chrome",
                BrowserProfileDirectory: "Profile 1",
                Paused: false,
                UsageWindows:
                [
                    new("session", 12, reference.AddHours(4), "ok"),
                    new("weekly_all", 34, reference.AddHours(72), "ok"),
                    new("weekly_scoped", 20, reference.AddHours(72), "ok", "Sonnet"),
                ],
                CiRoles: [],
                HasConsoleApiKey: true,
                HasCiToken: false,
                CostSettingsConfirmed: true,
                ApiCreditResetDay: 15),
            new(
                Email: "shared-prof-b@sandbox.test",
                Alias: "shared-prof-b",
                IsLive: false,
                HasCredentials: true,
                Browser: "chrome",
                BrowserProfileDirectory: "Profile 1",
                Paused: false,
                UsageWindows:
                [
                    new("session", 8, reference.AddHours(4), "ok"),
                    new("weekly_all", 41, reference.AddHours(80), "ok"),
                    new("weekly_scoped", 22, reference.AddHours(80), "ok", "Sonnet"),
                ],
                CiRoles: [],
                HasConsoleApiKey: false,
                HasCiToken: false,
                CostSettingsConfirmed: false,
                ApiCreditResetDay: null),
            new(
                Email: "near-limit@sandbox.test",
                Alias: "near-limit",
                IsLive: false,
                HasCredentials: true,
                Browser: "chrome",
                BrowserProfileDirectory: "Profile 5",
                Paused: false,
                UsageWindows:
                [
                    new("session", 82, reference.AddHours(1), "critical"),
                    new("weekly_all", 96, reference.AddHours(14), "critical"),
                    new("weekly_scoped", 88, reference.AddHours(14), "warning", "Sonnet"),
                ],
                CiRoles: [],
                HasConsoleApiKey: true,
                HasCiToken: true,
                CostSettingsConfirmed: true,
                ApiCreditResetDay: 20),
        ];

        List<SandboxKillSwitchScenario> orgSwitches = DefaultOrgKillSwitches(org, switchCatalog);
        List<SandboxRepoOverrideScenario> repoOverrides = DefaultRepoOverrides(repos, switchCatalog);

        List<SandboxOrgSecretScenario> orgSecrets = [];
        for (int i = 0; i < roleSpecs.Length; i++)
        {
            LaneRoleSpec spec = roleSpecs[i];
            DateTimeOffset updatedAt = reference.AddDays(-5 - i);
            orgSecrets.Add(new SandboxOrgSecretScenario(org, spec.Prefix + "_" + CiRole.TokenSuffix, "all", updatedAt));
            if (spec.Keyed)
            {
                orgSecrets.Add(new SandboxOrgSecretScenario(org, spec.Prefix + "_" + CiRole.KeySuffix, "all", updatedAt));
            }
        }

        JsonObject laneCatalog = BuildLaneCatalogJson(org, roleSpecs);
        List<SandboxLaneHistoryScenario> history = BuildDefaultLaneHistory(reference, org, roleSpecs);

        List<SandboxBrowserProfileScenario> browserProfiles =
        [
            new("chrome", "Default", "Desktop Primary", "live-desktop@sandbox.test"),
            new("chrome", "Profile 1", "Shared Work Profile", "shared-prof-a@sandbox.test"),
            new("chrome", "Profile 2", "Burn Pool 1", "burn-one@sandbox.test"),
            new("chrome", "Profile 3", "Burn Pool 2", "burn-two@sandbox.test"),
            new("chrome", "Profile 4", "CI Holder", "ci-holder@sandbox.test"),
            new("chrome", "Profile 5", "Near Limit", "near-limit@sandbox.test"),
        ];

        return new SandboxScenario(
            CurrentVersion,
            org,
            DefaultMachineId,
            DefaultMachineLabel,
            reference,
            repos,
            accounts,
            orgSwitches,
            repoOverrides,
            orgSecrets,
            laneCatalog,
            history,
            browserProfiles,
            new SandboxFaultState());
    }

    public static async Task<Result<SandboxScenario, string>> LoadFromFileAsync(string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Result<SandboxScenario, string>.Failure("scenario path must not be empty");
        }

        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            return Result<SandboxScenario, string>.Failure("scenario file not found: " + fullPath);
        }

        try
        {
            string json = await File.ReadAllTextAsync(fullPath, cancellationToken);
            return Parse(json);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result<SandboxScenario, string>.Failure("could not read scenario file " + fullPath + ": " + exception.Message);
        }
    }

    public static Result<SandboxScenario, string> Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Result<SandboxScenario, string>.Failure("scenario JSON is empty");
        }

        JsonObject root;
        try
        {
            if (JsonNode.Parse(json) is not JsonObject obj)
            {
                return Result<SandboxScenario, string>.Failure("scenario JSON must be an object");
            }

            root = obj;
        }
        catch (JsonException exception)
        {
            return Result<SandboxScenario, string>.Failure("scenario JSON could not be parsed: " + exception.Message);
        }

        return ParseObject(root);
    }

    public static Result<SandboxScenario, string> ParseObject(JsonObject root)
    {
        ArgumentNullException.ThrowIfNull(root);
        int version = JsonText.ReadInt32(root, "version") ?? CurrentVersion;
        string organization = JsonText.NonBlank(root, "organization") ?? DefaultOrganization;
        string machineId = JsonText.NonBlank(root, "machineId") ?? DefaultMachineId;
        string machineLabel = JsonText.NonBlank(root, "machineLabel") ?? DefaultMachineLabel;
        DateTimeOffset generatedAt = JsonText.Instant(root, "generatedAt") ?? TimeProvider.System.GetUtcNow();

        Result<List<string>?, string> laneRepos = ReadOptionalStringArray(root, "laneRepositories", trimNonBlank: true);
        if (laneRepos.IsFailure)
        {
            return Result<SandboxScenario, string>.Failure(laneRepos.Error);
        }

        Result<List<SandboxAccountScenario>, string> accounts = ParseAccounts(root, organization);
        if (accounts.IsFailure)
        {
            return Result<SandboxScenario, string>.Failure(accounts.Error);
        }

        Result<List<SandboxOrgSecretScenario>, string> orgSecrets = ParseOrgSecrets(root, organization, generatedAt);
        if (orgSecrets.IsFailure)
        {
            return Result<SandboxScenario, string>.Failure(orgSecrets.Error);
        }

        JsonObject laneCatalog = root["laneCatalog"] is JsonObject parsedCatalog
            ? (JsonObject)parsedCatalog.DeepClone()
            : BuildLaneCatalogFromAccounts(organization, accounts.Value);

        SandboxFaultState faults = root["faults"] is JsonObject faultObj
            ? new SandboxFaultState(
                JsonText.Bool(faultObj, "usageRateLimited") ?? false,
                JsonText.Bool(faultObj, "ghRateLimited") ?? false,
                JsonText.NonBlank(faultObj, "usageErrorDetail"))
            : new SandboxFaultState();

        return Result<SandboxScenario, string>.Success(new SandboxScenario(
            version,
            organization,
            machineId,
            machineLabel,
            generatedAt,
            laneRepos.Value ?? [.. DefaultLaneRepositories(organization)],
            accounts.Value,
            ParseKillSwitches(root, organization),
            ParseRepoOverrides(root),
            orgSecrets.Value,
            laneCatalog,
            ParseLaneHistory(root, organization),
            ParseBrowserProfiles(root),
            faults));
    }

    private static Result<List<SandboxAccountScenario>, string> ParseAccounts(JsonObject root, string organization)
    {
        List<SandboxAccountScenario> accounts = [];
        foreach (JsonObject item in JsonText.Objects(root["accounts"]))
        {
            Result<SandboxAccountScenario?, string> parsed = ParseAccount(item, organization);
            if (parsed.IsFailure)
            {
                return Result<List<SandboxAccountScenario>, string>.Failure(parsed.Error);
            }

            if (parsed.Value is SandboxAccountScenario account)
            {
                accounts.Add(account);
            }
        }

        return Result<List<SandboxAccountScenario>, string>.Success(accounts);
    }

    private static List<SandboxKillSwitchScenario> ParseKillSwitches(JsonObject root, string organization)
    {
        List<SandboxKillSwitchScenario> switches = [];
        foreach (JsonObject item in JsonText.Objects(root["orgKillSwitches"]))
        {
            if (JsonText.NonBlank(item, "name") is string name && JsonText.NonBlank(item, "value") is string value)
            {
                switches.Add(new SandboxKillSwitchScenario(
                    JsonText.NonBlank(item, "organization") ?? organization,
                    name,
                    value,
                    JsonText.NonBlank(item, "visibility") ?? "all"));
            }
        }

        return switches;
    }

    private static List<SandboxRepoOverrideScenario> ParseRepoOverrides(JsonObject root)
    {
        List<SandboxRepoOverrideScenario> overrides = [];
        foreach (JsonObject item in JsonText.Objects(root["repoOverrides"]))
        {
            if (JsonText.NonBlank(item, "repository") is string repo
                && JsonText.NonBlank(item, "name") is string name
                && JsonText.NonBlank(item, "value") is string value)
            {
                overrides.Add(new SandboxRepoOverrideScenario(repo, name, value));
            }
        }

        return overrides;
    }

    private static Result<List<SandboxOrgSecretScenario>, string> ParseOrgSecrets(
        JsonObject root,
        string organization,
        DateTimeOffset generatedAt)
    {
        List<SandboxOrgSecretScenario> secrets = [];
        foreach (JsonObject item in JsonText.Objects(root["orgSecrets"]))
        {
            if (JsonText.NonBlank(item, "name") is not string name)
            {
                continue;
            }

            Result<List<string>?, string> selected = ReadOptionalStringArray(item, "selectedRepositories", trimNonBlank: false);
            if (selected.IsFailure)
            {
                return Result<List<SandboxOrgSecretScenario>, string>.Failure(selected.Error);
            }

            secrets.Add(new SandboxOrgSecretScenario(
                JsonText.NonBlank(item, "organization") ?? organization,
                name,
                JsonText.NonBlank(item, "visibility") ?? "all",
                JsonText.Instant(item, "updatedAt") ?? generatedAt,
                selected.Value));
        }

        return Result<List<SandboxOrgSecretScenario>, string>.Success(secrets);
    }

    private static List<SandboxLaneHistoryScenario> ParseLaneHistory(JsonObject root, string organization)
    {
        List<SandboxLaneHistoryScenario> history = [];
        foreach (JsonObject item in JsonText.Objects(root["laneHistory"]))
        {
            if (JsonText.Instant(item, "at") is DateTimeOffset at
                && JsonText.NonBlank(item, "half") is string half
                && JsonText.NonBlank(item, "via") is string via)
            {
                history.Add(new SandboxLaneHistoryScenario(
                    at,
                    JsonText.NonBlank(item, "prefix") ?? string.Empty,
                    JsonText.NonBlank(item, "organization") ?? organization,
                    half,
                    JsonText.NonBlank(item, "account"),
                    JsonText.NonBlank(item, "previous"),
                    via));
            }
        }

        return history;
    }

    private static List<SandboxBrowserProfileScenario> ParseBrowserProfiles(JsonObject root)
    {
        List<SandboxBrowserProfileScenario> profiles = [];
        foreach (JsonObject item in JsonText.Objects(root["browserProfiles"]))
        {
            if (JsonText.NonBlank(item, "browser") is string browser
                && JsonText.NonBlank(item, "directory") is string directory
                && JsonText.NonBlank(item, "name") is string name)
            {
                profiles.Add(new SandboxBrowserProfileScenario(browser, directory, name, JsonText.NonBlank(item, "signedInAs")));
            }
        }

        return profiles;
    }

    public JsonObject ToJson() => new()
    {
        ["version"] = Version,
        ["organization"] = Organization,
        ["machineId"] = MachineId,
        ["machineLabel"] = MachineLabel,
        ["generatedAt"] = GeneratedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        ["laneRepositories"] = new JsonArray([.. LaneRepositories.Select(static r => (JsonNode)r)]),
        ["accounts"] = new JsonArray([.. Accounts.Select(AccountToJson)]),
        ["orgKillSwitches"] = new JsonArray([.. OrgKillSwitches.Select(static s => (JsonNode)new JsonObject
        {
            ["organization"] = s.Organization,
            ["name"] = s.Name,
            ["value"] = s.Value,
            ["visibility"] = s.Visibility,
        })]),
        ["repoOverrides"] = new JsonArray([.. RepoOverrides.Select(static r => (JsonNode)new JsonObject
        {
            ["repository"] = r.Repository,
            ["name"] = r.Name,
            ["value"] = r.Value,
        })]),
        ["orgSecrets"] = new JsonArray([.. OrgSecrets.Select(static s => (JsonNode)new JsonObject
        {
            ["organization"] = s.Organization,
            ["name"] = s.Name,
            ["visibility"] = s.Visibility,
            ["updatedAt"] = s.UpdatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["selectedRepositories"] = s.SelectedRepositories is null
                ? null
                : new JsonArray([.. s.SelectedRepositories.Select(static repo => (JsonNode)repo)]),
        })]),
        ["laneCatalog"] = LaneCatalog.DeepClone(),
        ["laneHistory"] = new JsonArray([.. LaneHistory.Select(static h => (JsonNode)new JsonObject
        {
            ["at"] = h.At.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["prefix"] = h.Prefix,
            ["organization"] = h.Organization,
            ["half"] = h.Half,
            ["account"] = h.Account,
            ["previous"] = h.Previous,
            ["via"] = h.Via,
        })]),
        ["browserProfiles"] = new JsonArray([.. BrowserProfiles.Select(static p => (JsonNode)new JsonObject
        {
            ["browser"] = p.Browser,
            ["directory"] = p.Directory,
            ["name"] = p.Name,
            ["signedInAs"] = p.SignedInAs,
        })]),
        ["faults"] = new JsonObject
        {
            ["usageRateLimited"] = Faults.UsageRateLimited,
            ["ghRateLimited"] = Faults.GhRateLimited,
            ["usageErrorDetail"] = Faults.UsageErrorDetail,
        },
    };

    private static JsonNode AccountToJson(SandboxAccountScenario account) => new JsonObject
    {
        ["email"] = account.Email,
        ["alias"] = account.Alias,
        ["isLive"] = account.IsLive,
        ["hasCredentials"] = account.HasCredentials,
        ["browser"] = account.Browser,
        ["browserProfileDirectory"] = account.BrowserProfileDirectory,
        ["paused"] = account.Paused,
        ["hasConsoleApiKey"] = account.HasConsoleApiKey,
        ["hasCiToken"] = account.HasCiToken,
        ["costSettingsConfirmed"] = account.CostSettingsConfirmed,
        ["apiCreditResetDay"] = account.ApiCreditResetDay,
        ["secondaryHolders"] = account.SecondaryHolders is null
            ? null
            : new JsonArray([.. account.SecondaryHolders.Select(static h => (JsonNode)h)]),
        ["usageWindows"] = new JsonArray([.. account.UsageWindows.Select(static w => (JsonNode)new JsonObject
        {
            ["kind"] = w.Kind,
            ["percent"] = w.Percent,
            ["resetsAt"] = w.ResetsAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["severity"] = w.Severity,
            ["scopeDisplayName"] = w.ScopeDisplayName,
            ["isActive"] = w.IsActive,
        })]),
        ["ciRoles"] = new JsonArray([.. account.CiRoles.Select(static r => (JsonNode)new JsonObject
        {
            ["prefix"] = r.Prefix,
            ["organization"] = r.Organization,
            ["keyed"] = r.Keyed,
            ["tokenSetOn"] = r.TokenSetOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["tokenSetAt"] = r.TokenSetAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["keySetOn"] = r.KeySetOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["keySetAt"] = r.KeySetAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["tokenSecretOverride"] = r.TokenSecretOverride,
        })]),
    };

    private static Result<SandboxAccountScenario?, string> ParseAccount(JsonObject obj, string defaultOrg)
    {
        if (JsonText.NonBlank(obj, "email") is not string email)
        {
            return Result<SandboxAccountScenario?, string>.Success(null);
        }

        Result<List<string>?, string> holders = ReadOptionalStringArray(obj, "secondaryHolders", trimNonBlank: true);
        if (holders.IsFailure)
        {
            return Result<SandboxAccountScenario?, string>.Failure(holders.Error);
        }

        return Result<SandboxAccountScenario?, string>.Success(new SandboxAccountScenario(
            email,
            JsonText.NonBlank(obj, "alias"),
            JsonText.Bool(obj, "isLive") ?? false,
            JsonText.Bool(obj, "hasCredentials") ?? true,
            JsonText.NonBlank(obj, "browser"),
            JsonText.NonBlank(obj, "browserProfileDirectory"),
            JsonText.Bool(obj, "paused") ?? false,
            ParseUsageWindows(obj),
            ParseCiRoles(obj, defaultOrg),
            JsonText.Bool(obj, "hasConsoleApiKey") ?? false,
            JsonText.Bool(obj, "hasCiToken") ?? false,
            JsonText.Bool(obj, "costSettingsConfirmed") ?? false,
            JsonText.ReadInt32(obj, "apiCreditResetDay"),
            holders.Value));
    }

    private static List<SandboxUsageWindowScenario> ParseUsageWindows(JsonObject account)
    {
        List<SandboxUsageWindowScenario> windows = [];
        foreach (JsonObject item in JsonText.Objects(account["usageWindows"]))
        {
            if (JsonText.NonBlank(item, "kind") is string kind && ReadDouble(item, "percent") is double percent)
            {
                windows.Add(new SandboxUsageWindowScenario(
                    kind,
                    percent,
                    JsonText.Instant(item, "resetsAt"),
                    JsonText.NonBlank(item, "severity"),
                    JsonText.NonBlank(item, "scopeDisplayName"),
                    JsonText.Bool(item, "isActive") ?? true));
            }
        }

        return windows;
    }

    private static List<SandboxCiRoleScenario> ParseCiRoles(JsonObject account, string defaultOrg) =>
    [
        .. JsonText.Objects(account["ciRoles"]).Select(role => new SandboxCiRoleScenario(
            JsonText.NonBlank(role, "prefix") ?? string.Empty,
            JsonText.NonBlank(role, "organization") ?? defaultOrg,
            JsonText.Bool(role, "keyed") ?? false,
            JsonText.Date(role, "tokenSetOn"),
            JsonText.Instant(role, "tokenSetAt"),
            JsonText.Date(role, "keySetOn"),
            JsonText.Instant(role, "keySetAt"),
            JsonText.NonBlank(role, "tokenSecretOverride"))),
    ];

    private static Result<List<string>?, string> ReadOptionalStringArray(JsonObject source, string fieldName, bool trimNonBlank)
    {
        if (source[fieldName] is not JsonArray array)
        {
            return Result<List<string>?, string>.Success(null);
        }

        List<string> values = new(array.Count);
        foreach (JsonNode? node in array)
        {
            if (node is not JsonValue value || !value.TryGetValue(out string? text))
            {
                return Result<List<string>?, string>.Failure(fieldName + " must contain only strings");
            }

            if (!trimNonBlank)
            {
                values.Add(text);
            }
            else if (!string.IsNullOrWhiteSpace(text))
            {
                values.Add(text.Trim());
            }
        }

        return Result<List<string>?, string>.Success(values);
    }

    private static JsonObject BuildLaneCatalogJson(
        string organization,
        LaneRoleSpec[] specs)
    {
        JsonArray roles = [];
        foreach ((string prefix, bool keyed, string category, string workflow) in specs)
        {
            string id = prefix.ToLowerInvariant().Replace('_', '-');
            string tokenSecret = prefix + "_" + CiRole.TokenSuffix;
            string keySecret = prefix + "_" + CiRole.KeySuffix;
            roles.Add(new JsonObject
            {
                ["id"] = id,
                ["secretPrefix"] = prefix,
                ["tokenSecret"] = tokenSecret,
                ["keySecret"] = keySecret,
                ["keyed"] = keyed,
                ["category"] = category,
                ["lanes"] = new JsonArray(new JsonObject
                {
                    ["id"] = id + "-lane",
                    ["workflow"] = workflow,
                    ["launcher"] = keyed ? "run-claude-cli" : "claude-code-action",
                    ["currentSecrets"] = keyed
                        ? new JsonArray(tokenSecret, keySecret)
                        : new JsonArray(tokenSecret),
                }),
            });
        }

        return new JsonObject
        {
            ["version"] = 1,
            ["org"] = organization,
            ["roles"] = roles,
        };
    }

    private static JsonObject BuildLaneCatalogFromAccounts(string organization, IReadOnlyList<SandboxAccountScenario> accounts)
    {
        LaneRoleSpec[] specs =
        [
            .. accounts
                .SelectMany(static a => a.CiRoles)
                .Where(static r => !string.IsNullOrWhiteSpace(r.Prefix))
                .GroupBy(static r => r.Prefix, StringComparer.OrdinalIgnoreCase)
                .Select(static group =>
                {
                    SandboxCiRoleScenario first = group.First();
                    return new LaneRoleSpec(
                        first.Prefix,
                        first.Keyed,
                        first.Keyed ? "pr-pipeline" : "review",
                        first.Prefix.ToLowerInvariant().Replace('_', '-') + ".yml");
                }),
        ];

        return BuildLaneCatalogJson(organization, specs);
    }

    private static List<SandboxLaneHistoryScenario> BuildDefaultLaneHistory(
        DateTimeOffset reference,
        string organization,
        LaneRoleSpec[] roleSpecs)
    {
        string[] rotationPool =
        [
            "burn-one@sandbox.test",
            "burn-two@sandbox.test",
            "shared-prof-a@sandbox.test",
            "near-limit@sandbox.test",
            "ci-holder@sandbox.test",
        ];
        string[] vias = [LaneVia.Assign, LaneVia.Push, LaneVia.AutoRotate, LaneVia.Edit];

        List<SandboxLaneHistoryScenario> entries = [];
        const int totalEntries = 35;
        for (int index = 0; index < totalEntries; index++)
        {
            LaneRoleSpec spec = roleSpecs[index % roleSpecs.Length];
            string half = spec.Keyed && index % 2 == 1 ? LaneHistoryEntry.KeyHalf : LaneHistoryEntry.TokenHalf;
            string previous = rotationPool[index % rotationPool.Length];
            string account = index >= totalEntries - roleSpecs.Length
                ? "ci-holder@sandbox.test"
                : rotationPool[(index + 1) % rotationPool.Length];
            string via = vias[index % vias.Length];
            DateTimeOffset at = reference.AddHours(-((totalEntries - index) * 14));
            entries.Add(new SandboxLaneHistoryScenario(at, spec.Prefix, organization, half, account, previous, via));
        }

        return entries;
    }

    private static double? ReadDouble(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue(out double parsed) ? parsed : null;

    private readonly record struct LaneRoleSpec(string Prefix, bool Keyed, string Category, string Workflow);
}
