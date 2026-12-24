using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;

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
    string? UsageErrorDetail = null);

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

    public static SandboxScenario CreateDefault(DateTimeOffset? now = null)
    {
        DateTimeOffset reference = now ?? TimeProvider.System.GetUtcNow();
        var today = DateOnly.FromDateTime(reference.UtcDateTime);
        string org = DefaultOrganization;
        IReadOnlyList<string> repos = DefaultLaneRepositories(org);

        (string Prefix, bool Keyed, string Category, string Workflow)[] roleSpecs =
        [
            ("INTAKE", true, "intake", "intake-triage.yml"),
            ("PR_UNBLOCK", true, "pr-pipeline", "pr-unblock.yml"),
            ("PR_VERIFY", true, "pr-pipeline", "pr-verify.yml"),
            ("AUTOMATIONS", true, "maintenance", "maintenance-audit.yml"),
            ("REVIEWS", false, "review", "pr-review-hosted.yml"),
            ("REVIEWS_SECURITY", false, "review", "pr-review-security-hosted.yml"),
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

        List<SandboxKillSwitchScenario> orgSwitches =
        [
            new(org, "AUTOMATION_LANES_ENABLED", "true"),
            new(org, "METERED_API_KEYS_ENABLED", "false"),
            new(org, "PR_REVIEW_DISABLED", "false"),
            new(org, "SECURITY_REVIEW_DISABLED", "false"),
            new(org, "ANTHROPIC_PROVIDER_DISABLED", "false"),
            new(org, "OPENAI_PROVIDER_DISABLED", "false"),
        ];

        List<SandboxRepoOverrideScenario> repoOverrides =
        [
            new(repos[0], "AUTOMATION_LANES_REPO_ENABLED", "true"),
            new(repos[1], "PR_REVIEW_DISABLED", "true"),
        ];

        List<SandboxOrgSecretScenario> orgSecrets = [];
        for (int i = 0; i < roleSpecs.Length; i++)
        {
            (string Prefix, bool Keyed, string Category, string Workflow) spec = roleSpecs[i];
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

    public static Result<SandboxScenario, string> ParseObject(JsonObject root, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        int version = ReadInt(root, "version") ?? CurrentVersion;
        string organization = JsonText.NonBlank(root, "organization") ?? DefaultOrganization;
        string machineId = JsonText.NonBlank(root, "machineId") ?? DefaultMachineId;
        string machineLabel = JsonText.NonBlank(root, "machineLabel") ?? DefaultMachineLabel;
        DateTimeOffset generatedAt = ReadInstant(root, "generatedAt") ?? (clock ?? TimeProvider.System).GetUtcNow();

        List<string> laneRepos;
        if (root["laneRepositories"] is JsonArray repoArray)
        {
            Result<List<string>, string> parsedRepos = ReadStringArray(repoArray, "laneRepositories", trimNonBlank: true);
            if (parsedRepos.IsFailure)
            {
                return Result<SandboxScenario, string>.Failure(parsedRepos.Error);
            }

            laneRepos = parsedRepos.Value;
        }
        else
        {
            laneRepos = [.. DefaultLaneRepositories(organization)];
        }

        List<SandboxAccountScenario> accounts = [];
        if (root["accounts"] is JsonArray accountsArray)
        {
            foreach (JsonNode? item in accountsArray)
            {
                if (item is JsonObject obj)
                {
                    Result<SandboxAccountScenario?, string> parsedAccount = ParseAccount(obj, organization);
                    if (parsedAccount.IsFailure)
                    {
                        return Result<SandboxScenario, string>.Failure(parsedAccount.Error);
                    }

                    if (parsedAccount.Value is SandboxAccountScenario account)
                    {
                        accounts.Add(account);
                    }
                }
            }
        }

        List<SandboxKillSwitchScenario> orgSwitches = [];
        if (root["orgKillSwitches"] is JsonArray switchArray)
        {
            foreach (JsonNode? item in switchArray)
            {
                if (item is JsonObject obj
                    && JsonText.NonBlank(obj, "name") is string name
                    && JsonText.NonBlank(obj, "value") is string value)
                {
                    orgSwitches.Add(new SandboxKillSwitchScenario(
                        JsonText.NonBlank(obj, "organization") ?? organization,
                        name,
                        value,
                        JsonText.NonBlank(obj, "visibility") ?? "all"));
                }
            }
        }

        List<SandboxRepoOverrideScenario> repoOverrides = [];
        if (root["repoOverrides"] is JsonArray overrideArray)
        {
            foreach (JsonNode? item in overrideArray)
            {
                if (item is JsonObject obj
                    && JsonText.NonBlank(obj, "repository") is string repo
                    && JsonText.NonBlank(obj, "name") is string name
                    && JsonText.NonBlank(obj, "value") is string value)
                {
                    repoOverrides.Add(new SandboxRepoOverrideScenario(repo, name, value));
                }
            }
        }

        List<SandboxOrgSecretScenario> orgSecrets = [];
        if (root["orgSecrets"] is JsonArray secretArray)
        {
            foreach (JsonNode? item in secretArray)
            {
                if (item is JsonObject obj && JsonText.NonBlank(obj, "name") is string name)
                {
                    List<string>? selected = null;
                    if (obj["selectedRepositories"] is JsonArray sel)
                    {
                        Result<List<string>, string> parsedSelected = ReadStringArray(sel, "selectedRepositories", trimNonBlank: false);
                        if (parsedSelected.IsFailure)
                        {
                            return Result<SandboxScenario, string>.Failure(parsedSelected.Error);
                        }

                        selected = parsedSelected.Value;
                    }

                    orgSecrets.Add(new SandboxOrgSecretScenario(
                        JsonText.NonBlank(obj, "organization") ?? organization,
                        name,
                        JsonText.NonBlank(obj, "visibility") ?? "all",
                        ReadInstant(obj, "updatedAt") ?? generatedAt,
                        selected));
                }
            }
        }

        List<SandboxLaneHistoryScenario> history = [];
        if (root["laneHistory"] is JsonArray historyArray)
        {
            foreach (JsonNode? item in historyArray)
            {
                if (item is JsonObject obj
                    && ReadInstant(obj, "at") is DateTimeOffset at
                    && JsonText.NonBlank(obj, "half") is string half
                    && JsonText.NonBlank(obj, "via") is string via)
                {
                    history.Add(new SandboxLaneHistoryScenario(
                        at,
                        JsonText.NonBlank(obj, "prefix") ?? string.Empty,
                        JsonText.NonBlank(obj, "organization") ?? organization,
                        half,
                        JsonText.NonBlank(obj, "account"),
                        JsonText.NonBlank(obj, "previous"),
                        via));
                }
            }
        }

        List<SandboxBrowserProfileScenario> browserProfiles = [];
        if (root["browserProfiles"] is JsonArray profileArray)
        {
            foreach (JsonNode? item in profileArray)
            {
                if (item is JsonObject obj
                    && JsonText.NonBlank(obj, "browser") is string browser
                    && JsonText.NonBlank(obj, "directory") is string dir
                    && JsonText.NonBlank(obj, "name") is string name)
                {
                    browserProfiles.Add(new SandboxBrowserProfileScenario(
                        browser,
                        dir,
                        name,
                        JsonText.NonBlank(obj, "signedInAs")));
                }
            }
        }

        JsonObject laneCatalog = root["laneCatalog"] is JsonObject parsedCatalog
            ? (JsonObject)parsedCatalog.DeepClone()
            : BuildLaneCatalogFromAccounts(organization, accounts);

        SandboxFaultState faults = root["faults"] is JsonObject faultObj
            ? new SandboxFaultState(
                ReadBool(faultObj, "usageRateLimited"),
                ReadBool(faultObj, "ghRateLimited"),
                JsonText.NonBlank(faultObj, "usageErrorDetail"))
            : new SandboxFaultState();

        return Result<SandboxScenario, string>.Success(new SandboxScenario(
            version,
            organization,
            machineId,
            machineLabel,
            generatedAt,
            laneRepos,
            accounts,
            orgSwitches,
            repoOverrides,
            orgSecrets,
            laneCatalog,
            history,
            browserProfiles,
            faults));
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

        List<SandboxUsageWindowScenario> windows = [];
        if (obj["usageWindows"] is JsonArray windowArray)
        {
            foreach (JsonNode? item in windowArray)
            {
                if (item is JsonObject w
                    && JsonText.NonBlank(w, "kind") is string kind
                    && ReadDouble(w, "percent") is double pct)
                {
                    windows.Add(new SandboxUsageWindowScenario(
                        kind,
                        pct,
                        ReadInstant(w, "resetsAt"),
                        JsonText.NonBlank(w, "severity"),
                        JsonText.NonBlank(w, "scopeDisplayName"),
                        !(w["isActive"] is JsonValue active && active.TryGetValue(out bool isActive)) || isActive));
                }
            }
        }

        List<SandboxCiRoleScenario> roles = [];
        if (obj["ciRoles"] is JsonArray roleArray)
        {
            foreach (JsonNode? item in roleArray)
            {
                if (item is JsonObject r)
                {
                    roles.Add(new SandboxCiRoleScenario(
                        JsonText.NonBlank(r, "prefix") ?? string.Empty,
                        JsonText.NonBlank(r, "organization") ?? defaultOrg,
                        ReadBool(r, "keyed"),
                        ReadDate(r, "tokenSetOn"),
                        ReadInstant(r, "tokenSetAt"),
                        ReadDate(r, "keySetOn"),
                        ReadInstant(r, "keySetAt"),
                        JsonText.NonBlank(r, "tokenSecretOverride")));
                }
            }
        }

        List<string>? holders = null;
        if (obj["secondaryHolders"] is JsonArray holderArray)
        {
            Result<List<string>, string> parsedHolders = ReadStringArray(holderArray, "secondaryHolders", trimNonBlank: true);
            if (parsedHolders.IsFailure)
            {
                return Result<SandboxAccountScenario?, string>.Failure(parsedHolders.Error);
            }

            holders = parsedHolders.Value;
        }

        return Result<SandboxAccountScenario?, string>.Success(new SandboxAccountScenario(
            email,
            JsonText.NonBlank(obj, "alias"),
            ReadBool(obj, "isLive"),
            !(obj["hasCredentials"] is JsonValue cred && cred.TryGetValue(out bool hasCred)) || hasCred,
            JsonText.NonBlank(obj, "browser"),
            JsonText.NonBlank(obj, "browserProfileDirectory"),
            ReadBool(obj, "paused"),
            windows,
            roles,
            ReadBool(obj, "hasConsoleApiKey"),
            ReadBool(obj, "hasCiToken"),
            ReadBool(obj, "costSettingsConfirmed"),
            ReadInt(obj, "apiCreditResetDay"),
            holders));
    }

    private static Result<List<string>, string> ReadStringArray(JsonArray array, string fieldName, bool trimNonBlank)
    {
        List<string> values = new(array.Count);
        foreach (JsonNode? node in array)
        {
            if (node is not JsonValue value || !value.TryGetValue(out string? text))
            {
                return Result<List<string>, string>.Failure(fieldName + " must contain only strings");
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

        return Result<List<string>, string>.Success(values);
    }

    private static JsonObject BuildLaneCatalogJson(
        string organization,
        (string Prefix, bool Keyed, string Category, string Workflow)[] specs)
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
        (string Prefix, bool Keyed, string Category, string Workflow)[] specs =
        [
            .. accounts
                .SelectMany(static a => a.CiRoles)
                .Where(static r => !string.IsNullOrWhiteSpace(r.Prefix))
                .GroupBy(static r => r.Prefix, StringComparer.OrdinalIgnoreCase)
                .Select(static group =>
                {
                    SandboxCiRoleScenario first = group.First();
                    return (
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
        (string Prefix, bool Keyed, string Category, string Workflow)[] roleSpecs)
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
            (string Prefix, bool Keyed, string Category, string Workflow) spec = roleSpecs[index % roleSpecs.Length];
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

    private static bool ReadBool(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue(out bool parsed) && parsed;

    private static int? ReadInt(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue(out int parsed) ? parsed : null;

    private static double? ReadDouble(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue(out double parsed) ? parsed : null;

    private static DateTimeOffset? ReadInstant(JsonObject obj, string key) =>
        JsonText.NonBlank(obj, key) is string text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed)
            ? parsed
            : null;

    private static DateOnly? ReadDate(JsonObject obj, string key) =>
        JsonText.NonBlank(obj, key) is string text
        && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsed)
            ? parsed
            : null;
}
