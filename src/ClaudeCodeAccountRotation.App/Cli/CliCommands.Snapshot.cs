using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Sandbox;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;

namespace ClaudeCodeAccountRotation.App.Cli;

internal static partial class CliSnapshotCommand
{
    public const string SubcommandName = "snapshot-redacted";

    private const string DashboardPath = "/api/dashboard";

    private const string StatusPath = "/api/status";

    private static readonly JsonSerializerOptions _indentedOptions = new() { WriteIndented = true };

    private static readonly HashSet<string> _knownRolePrefixes = new(
        ["INTAKE", "PR_UNBLOCK", "PR_VERIFY", "AUTOMATIONS", "REVIEWS", "REVIEWS_SECURITY", "ISSUE_LANE"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> _knownSides = new(
        ["windows", "wsl", "local"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> _knownLaneCategories = new(
        ["intake", "pr-pipeline", "maintenance", "review"],
        StringComparer.OrdinalIgnoreCase);

    public static async Task<int> RunSnapshotRedactedAsync(
        IReadOnlyList<string> args,
        HttpClient client,
        (string Url, string Token)? running,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        Result<string?, string> parsedArgs = ParseOutputOption(args);
        if (parsedArgs.IsFailure)
        {
            await stderr.WriteLineAsync(parsedArgs.Error.AsMemory(), cancellationToken);
            return 2;
        }

        if (running is not (string, string) leader)
        {
            await stderr.WriteLineAsync("No running leader instance found (instance.url missing or stale). Start the service first.".AsMemory(), cancellationToken);
            return 1;
        }

        Result<(JsonObject Dashboard, JsonObject Status), string> read = await ReadLeaderAsync(client, leader, cancellationToken);
        if (read.IsFailure)
        {
            await stderr.WriteLineAsync(read.Error.AsMemory(), cancellationToken);
            return 1;
        }

        SandboxScenario redacted = RedactToScenario(read.Value.Dashboard, read.Value.Status);
        string outputJson = redacted.ToJson().ToJsonString(_indentedOptions);

        if (parsedArgs.Value is string outputPath)
        {
            string fullPath = Path.GetFullPath(outputPath);
            string? directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllTextAsync(fullPath, outputJson + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);
            await stdout.WriteLineAsync(("Wrote redacted sandbox scenario to " + fullPath).AsMemory(), cancellationToken);
            return 0;
        }

        await stdout.WriteLineAsync(outputJson.AsMemory(), cancellationToken);
        return 0;
    }

    private static async Task<Result<(JsonObject Dashboard, JsonObject Status), string>> ReadLeaderAsync(
        HttpClient client,
        (string Url, string Token) leader,
        CancellationToken cancellationToken)
    {
        Result<string, string> dashboard = await FetchBodyAsync(client, leader, DashboardPath, cancellationToken);
        if (dashboard.IsFailure)
        {
            return Result<(JsonObject, JsonObject), string>.Failure(dashboard.Error);
        }

        Result<string, string> status = await FetchBodyAsync(client, leader, StatusPath, cancellationToken);
        if (status.IsFailure)
        {
            return Result<(JsonObject, JsonObject), string>.Failure(status.Error);
        }

        try
        {
            if (JsonNode.Parse(dashboard.Value) is not JsonObject dashboardJson)
            {
                return Result<(JsonObject, JsonObject), string>.Failure("GET " + DashboardPath + " did not return a JSON object.");
            }

            return JsonNode.Parse(status.Value) is JsonObject statusJson
                ? Result<(JsonObject, JsonObject), string>.Success((dashboardJson, statusJson))
                : Result<(JsonObject, JsonObject), string>.Failure("GET " + StatusPath + " did not return a JSON object.");
        }
        catch (JsonException exception)
        {
            return Result<(JsonObject, JsonObject), string>.Failure("Leader returned malformed JSON: " + exception.Message);
        }
    }

    private static async Task<Result<string, string>> FetchBodyAsync(
        HttpClient client,
        (string Url, string Token) leader,
        string path,
        CancellationToken cancellationToken)
    {
        Result<CliCommands.CliResponse, string> response = await CliCommands.SendAsync(
            client, leader.Url, leader.Token, new CliCommands.CliRequest(HttpMethod.Get, path, null), cancellationToken);
        if (response.IsFailure)
        {
            return Result<string, string>.Failure(response.Error);
        }

        return response.Value.IsSuccess
            ? Result<string, string>.Success(response.Value.Body)
            : Result<string, string>.Failure(
                "GET " + path + " failed with HTTP " + response.Value.StatusCode.ToString(CultureInfo.InvariantCulture));
    }

    internal static SandboxScenario RedactToScenario(JsonObject dashboard, JsonObject status, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(dashboard);
        ArgumentNullException.ThrowIfNull(status);

        DateTimeOffset capturedAt = ReadInstant(dashboard, "capturedAt") ?? (clock ?? TimeProvider.System).GetUtcNow();
        Dictionary<string, string> orgMap = BuildOrganizationMap(dashboard);
        string primaryOrg = PrimaryOrganization(dashboard, orgMap);
        string localMachineId = "machine-01";
        string localMachineLabel = "machine-01";
        string localSide = JsonText.NonBlank(status, "localSide") ?? JsonText.NonBlank(dashboard, "localSide") ?? "local";

        RedactionMaps maps = new(
            BuildEmailMap(dashboard, status),
            orgMap,
            BuildRolePrefixMap(dashboard),
            primaryOrg,
            CollectSecondaryHolders(status, localSide));
        List<SandboxAccountScenario> accounts =
        [
            .. JsonText.Objects(dashboard["accounts"]).Select(card => RedactAccount(card, maps)).OfType<SandboxAccountScenario>(),
        ];

        List<SandboxOrgSecretScenario> orgSecrets = BuildSecretsForAccounts(accounts, capturedAt);
        List<SandboxKillSwitchScenario> orgSwitches =
        [
            new(primaryOrg, "AUTOMATION_LANES_ENABLED", "true"),
            new(primaryOrg, "METERED_API_KEYS_ENABLED", "false"),
            new(primaryOrg, "PR_REVIEW_DISABLED", "false"),
            new(primaryOrg, "SECURITY_REVIEW_DISABLED", "false"),
            new(primaryOrg, "ANTHROPIC_PROVIDER_DISABLED", "false"),
            new(primaryOrg, "OPENAI_PROVIDER_DISABLED", "false"),
        ];

        IReadOnlyList<string> laneRepos = [primaryOrg + "/repo-01", primaryOrg + "/repo-02"];
        List<SandboxRepoOverrideScenario> repoOverrides =
        [
            new(laneRepos[0], "AUTOMATION_LANES_REPO_ENABLED", "true"),
            new(laneRepos[1], "PR_REVIEW_DISABLED", "true"),
        ];

        JsonObject laneCatalog = BuildRedactedLaneCatalog(dashboard["laneCatalog"] as JsonObject, accounts, maps.RolePrefixes, primaryOrg);

        return new SandboxScenario(
            SandboxScenario.CurrentVersion,
            primaryOrg,
            localMachineId,
            localMachineLabel,
            capturedAt,
            laneRepos,
            accounts,
            orgSwitches,
            repoOverrides,
            orgSecrets,
            laneCatalog,
            [],
            BrowserProfilesOf(accounts),
            new SandboxFaultState());
    }

    private sealed record RedactionMaps(
        Dictionary<string, string> Emails,
        Dictionary<string, string> Organizations,
        Dictionary<string, string> RolePrefixes,
        string FallbackOrganization,
        Dictionary<string, List<string>> SecondaryHolders)
    {
        public Dictionary<string, string> CustomProfiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static string PrimaryOrganization(JsonObject dashboard, Dictionary<string, string> orgMap) =>
        JsonText.NonBlank(dashboard["laneCatalog"] as JsonObject, "organization") is string rawOrg
        && orgMap.TryGetValue(rawOrg, out string? mapped)
            ? mapped
            : orgMap.Values.FirstOrDefault() ?? SandboxScenario.DefaultOrganization;

    private static SandboxAccountScenario? RedactAccount(JsonObject card, RedactionMaps maps)
    {
        string? rawEmail = JsonText.NonBlank(card, "email");
        if (rawEmail is null || !maps.Emails.TryGetValue(rawEmail, out string? anonEmail))
        {
            return null;
        }

        JsonObject roster = card["roster"] as JsonObject ?? [];
        return new SandboxAccountScenario(
            anonEmail,
            anonEmail[..anonEmail.IndexOf('@', StringComparison.Ordinal)],
            ReadBool(card, "isLive"),
            ReadBool(card, "hasCredentials"),
            SanitizeBrowserFamily(JsonText.NonBlank(roster, "browser")),
            SanitizeProfileDirectory(JsonText.NonBlank(roster, "browserProfileDirectory"), maps.CustomProfiles),
            ReadBool(roster, "paused"),
            ExtractUsageWindows(card["usage"] as JsonObject),
            ExtractCiRoles(roster["ciRoles"] as JsonArray, maps.Organizations, maps.RolePrefixes, maps.FallbackOrganization),
            JsonText.NonBlank(roster, "consoleApiKeySetOn") is not null,
            JsonText.NonBlank(roster, "ciTokenStoredOn") is not null,
            JsonText.NonBlank(roster, "costSettingsConfirmedOn") is not null,
            ReadInt(roster, "apiCreditResetDay"),
            maps.SecondaryHolders.GetValueOrDefault(rawEmail));
    }

    private static List<SandboxBrowserProfileScenario> BrowserProfilesOf(List<SandboxAccountScenario> accounts)
    {
        List<SandboxBrowserProfileScenario> profiles = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (SandboxAccountScenario account in accounts)
        {
            if (account.Browser is string browser
                && account.BrowserProfileDirectory is string directory
                && seen.Add(browser + "::" + directory))
            {
                profiles.Add(new SandboxBrowserProfileScenario(browser, directory, directory, account.Email));
            }
        }

        return profiles;
    }

    private static Result<string?, string> ParseOutputOption(IReadOnlyList<string> args)
    {
        string? outputPath = null;
        int index = 0;
        while (index < args.Count)
        {
            string current = args[index];
            switch (current)
            {
                case "--output" or "-o":
                    if (index + 1 >= args.Count || string.IsNullOrWhiteSpace(args[index + 1]))
                    {
                        return Result<string?, string>.Failure("--output requires a destination file path");
                    }

                    outputPath = args[++index];
                    break;
                default:
                    return Result<string?, string>.Failure("unknown snapshot-redacted option: " + current);
            }

            index++;
        }

        return Result<string?, string>.Success(outputPath);
    }

    private static Dictionary<string, string> BuildEmailMap(JsonObject dashboard, JsonObject status)
    {
        SortedSet<string> rawEmails = new(StringComparer.OrdinalIgnoreCase);

        if (dashboard["liveAccount"] is JsonObject live && JsonText.NonBlank(live, "email") is string liveEmail)
        {
            rawEmails.Add(liveEmail);
        }

        if (dashboard["accounts"] is JsonArray accounts)
        {
            foreach (JsonObject card in accounts.OfType<JsonObject>())
            {
                if (JsonText.NonBlank(card, "email") is string email)
                {
                    rawEmails.Add(email);
                }
            }
        }

        if (status["activeSides"] is JsonArray sides)
        {
            foreach (JsonObject side in sides.OfType<JsonObject>())
            {
                if (JsonText.NonBlank(side, "account") is string email)
                {
                    rawEmails.Add(email);
                }
            }
        }

        Dictionary<string, string> map = new(StringComparer.OrdinalIgnoreCase);
        int sequence = 1;
        foreach (string raw in rawEmails)
        {
            map[raw] = "acct-" + sequence.ToString("D2", CultureInfo.InvariantCulture) + "@sandbox.test";
            sequence++;
        }

        return map;
    }

    private static IEnumerable<JsonObject> RosterRoles(JsonObject dashboard) =>
        JsonText.Objects(dashboard["accounts"]).SelectMany(static card => JsonText.Objects((card["roster"] as JsonObject)?["ciRoles"]));

    private static Dictionary<string, string> BuildOrganizationMap(JsonObject dashboard)
    {
        SortedSet<string> orgs = new(
            RosterRoles(dashboard)
                .Append(dashboard["laneCatalog"] as JsonObject)
                .Select(static source => JsonText.NonBlank(source, "organization"))
                .OfType<string>(),
            StringComparer.OrdinalIgnoreCase);

        Dictionary<string, string> map = new(StringComparer.OrdinalIgnoreCase);
        int sequence = 1;
        foreach (string raw in orgs)
        {
            map[raw] = sequence == 1
                ? SandboxScenario.DefaultOrganization
                : SandboxScenario.DefaultOrganization + "-" + sequence.ToString("D2", CultureInfo.InvariantCulture);
            sequence++;
        }

        return map;
    }

    private static Dictionary<string, string> BuildRolePrefixMap(JsonObject dashboard)
    {
        SortedSet<string> prefixes = new(
            JsonText.Objects((dashboard["laneCatalog"] as JsonObject)?["roles"])
                .Concat(RosterRoles(dashboard))
                .Select(static role => JsonText.NonBlank(role, "prefix")?.Trim())
                .OfType<string>(),
            StringComparer.OrdinalIgnoreCase);

        Dictionary<string, string> map = new(StringComparer.OrdinalIgnoreCase);
        int unknownSequence = 1;
        foreach (string raw in prefixes)
        {
            if (_knownRolePrefixes.Contains(raw))
            {
                map[raw] = raw.ToUpperInvariant();
            }
            else
            {
                map[raw] = "ROLE_" + unknownSequence.ToString("D2", CultureInfo.InvariantCulture);
                unknownSequence++;
            }
        }

        return map;
    }

    private static Dictionary<string, List<string>> CollectSecondaryHolders(JsonObject status, string localSide)
    {
        Dictionary<string, List<string>> result = new(StringComparer.OrdinalIgnoreCase);
        if (status["activeSides"] is not JsonArray sides)
        {
            return result;
        }

        string? localMachineId = JsonText.NonBlank(status, "machineId");
        foreach (JsonObject sideObj in sides.OfType<JsonObject>())
        {
            string? entryMachineId = JsonText.NonBlank(sideObj, "machineId");
            if (localMachineId is not null
                && entryMachineId is not null
                && !string.Equals(entryMachineId, localMachineId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? account = JsonText.NonBlank(sideObj, "account");
            string? side = JsonText.NonBlank(sideObj, "side");
            if (account is null || side is null || string.Equals(side, localSide, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string normalizedSide = side.Trim().ToLowerInvariant();
            if (!_knownSides.Contains(normalizedSide))
            {
                continue;
            }

            if (!result.TryGetValue(account, out List<string>? list))
            {
                list = [];
                result[account] = list;
            }

            if (!list.Contains(normalizedSide, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(normalizedSide);
            }
        }

        return result;
    }

    private static List<SandboxUsageWindowScenario> ExtractUsageWindows(JsonObject? usageObj)
    {
        List<SandboxUsageWindowScenario> windows = [];
        if (usageObj?["limits"] is not JsonArray limits)
        {
            return windows;
        }

        foreach (JsonObject limit in limits.OfType<JsonObject>())
        {
            if (JsonText.NonBlank(limit, "kind") is not string kind)
            {
                continue;
            }

            if (limit["percent"] is not JsonValue pctVal || !pctVal.TryGetValue(out double pct))
            {
                continue;
            }

            windows.Add(new SandboxUsageWindowScenario(
                kind,
                Math.Clamp(pct, 0, 100),
                ReadInstant(limit, "resetsAt"),
                JsonText.NonBlank(limit, "severity")));
        }

        return windows;
    }

    private static List<SandboxCiRoleScenario> ExtractCiRoles(
        JsonArray? rawRoles,
        Dictionary<string, string> orgMap,
        Dictionary<string, string> rolePrefixMap,
        string fallbackOrg)
    {
        List<SandboxCiRoleScenario> roles = [];
        if (rawRoles is null)
        {
            return roles;
        }

        foreach (JsonObject role in rawRoles.OfType<JsonObject>())
        {
            string rawPrefix = JsonText.NonBlank(role, "prefix")?.Trim() ?? string.Empty;
            string prefix = string.Empty;
            if (rawPrefix.Length > 0)
            {
                prefix = rolePrefixMap.TryGetValue(rawPrefix, out string? mappedPrefix) ? mappedPrefix : "ROLE_00";
            }
            string? rawOrg = JsonText.NonBlank(role, "organization");
            string anonOrg = rawOrg is not null && orgMap.TryGetValue(rawOrg, out string? mapped) ? mapped : fallbackOrg;
            bool keyed = JsonText.NonBlank(role, "keySecret") is not null;
            roles.Add(new SandboxCiRoleScenario(
                prefix,
                anonOrg,
                keyed,
                ReadDate(role, "tokenSetOn"),
                ReadInstant(role, "tokenSetAt"),
                keyed ? ReadDate(role, "keySetOn") : null,
                keyed ? ReadInstant(role, "keySetAt") : null));
        }

        return roles;
    }

    private static List<SandboxOrgSecretScenario> BuildSecretsForAccounts(
        IReadOnlyList<SandboxAccountScenario> accounts,
        DateTimeOffset capturedAt)
    {
        Dictionary<string, SandboxOrgSecretScenario> secrets = new(StringComparer.OrdinalIgnoreCase);
        foreach (SandboxCiRoleScenario role in accounts.SelectMany(static a => a.CiRoles))
        {
            if (string.IsNullOrWhiteSpace(role.Prefix))
            {
                continue;
            }

            string tokenName = role.Prefix + "_" + CiRole.TokenSuffix;
            secrets[role.Organization + "::" + tokenName] = new SandboxOrgSecretScenario(
                role.Organization,
                tokenName,
                "all",
                role.TokenSetAt ?? capturedAt);

            if (role.Keyed)
            {
                string keyName = role.Prefix + "_" + CiRole.KeySuffix;
                secrets[role.Organization + "::" + keyName] = new SandboxOrgSecretScenario(
                    role.Organization,
                    keyName,
                    "all",
                    role.KeySetAt ?? capturedAt);
            }
        }

        return [.. secrets.Values.OrderBy(static s => s.Name, StringComparer.OrdinalIgnoreCase)];
    }

    private static JsonObject BuildRedactedLaneCatalog(
        JsonObject? rawCatalog,
        IReadOnlyList<SandboxAccountScenario> accounts,
        Dictionary<string, string> rolePrefixMap,
        string primaryOrg)
    {
        IEnumerable<(string Prefix, bool Keyed, string? Category)> catalogRoles = JsonText.Objects(rawCatalog?["roles"])
            .Where(static role => JsonText.NonBlank(role, "prefix") is not null)
            .Select(role => (
                rolePrefixMap.GetValueOrDefault(JsonText.NonBlank(role, "prefix")!.Trim(), "ROLE_00"),
                ReadBool(role, "keyed"),
                KnownCategory(JsonText.NonBlank(role, "category")?.Trim())));
        IEnumerable<(string Prefix, bool Keyed, string? Category)> accountRoles = accounts
            .SelectMany(static account => account.CiRoles)
            .Where(static role => !string.IsNullOrWhiteSpace(role.Prefix))
            .Select(static role => (role.Prefix, role.Keyed, (string?)null));
        JsonArray roles =
        [
            .. catalogRoles
                .Concat(accountRoles)
                .DistinctBy(static role => role.Prefix, StringComparer.OrdinalIgnoreCase)
                .Select(static role => LaneRole(role.Prefix, role.Keyed, role.Category)),
        ];

        return new JsonObject
        {
            ["version"] = 1,
            ["org"] = primaryOrg,
            ["roles"] = roles,
        };
    }

    private static string? KnownCategory(string? category) =>
        category is not null && _knownLaneCategories.Contains(category) ? category.ToLowerInvariant() : null;

    private static JsonObject LaneRole(string prefix, bool keyed, string? category)
    {
        string id = prefix.ToLowerInvariant().Replace('_', '-');
        string tokenSecret = prefix + "_" + CiRole.TokenSuffix;
        string keySecret = prefix + "_" + CiRole.KeySuffix;
        return new JsonObject
        {
            ["id"] = id,
            ["secretPrefix"] = prefix,
            ["tokenSecret"] = tokenSecret,
            ["keySecret"] = keySecret,
            ["keyed"] = keyed,
            ["category"] = category ?? (keyed ? "pr-pipeline" : "review"),
            ["lanes"] = new JsonArray(new JsonObject
            {
                ["id"] = id + "-lane",
                ["workflow"] = id + ".yml",
                ["launcher"] = keyed ? "run-claude-cli" : "claude-code-action",
                ["currentSecrets"] = keyed ? new JsonArray(tokenSecret, keySecret) : new JsonArray(tokenSecret),
            }),
        };
    }

    private static string? SanitizeBrowserFamily(string? browser) =>
        browser is not null && Enum.TryParse(browser, ignoreCase: true, out BrowserFamily parsed)
            ? parsed.ToString().ToLowerInvariant()
            : null;

    private static string? SanitizeProfileDirectory(string? directory, Dictionary<string, string> customProfileMap)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        string trimmed = directory.Trim();
        if (trimmed.Contains('/', StringComparison.Ordinal)
            || trimmed.Contains('\\', StringComparison.Ordinal)
            || trimmed.Contains('@', StringComparison.Ordinal)
            || trimmed.Contains(':', StringComparison.Ordinal))
        {
            return null;
        }

        if (string.Equals(trimmed, "Default", StringComparison.OrdinalIgnoreCase))
        {
            return "Default";
        }

        if (StandardProfileDirectoryPattern().IsMatch(trimmed))
        {
            return "Profile " + trimmed["Profile ".Length..];
        }

        if (!customProfileMap.TryGetValue(trimmed, out string? mapped))
        {
            mapped = "Profile " + (customProfileMap.Count + 1).ToString("D2", CultureInfo.InvariantCulture);
            customProfileMap[trimmed] = mapped;
        }

        return mapped;
    }

    [GeneratedRegex(@"^Profile [0-9]+$", RegexOptions.IgnoreCase)]
    private static partial Regex StandardProfileDirectoryPattern();

    private static bool ReadBool(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue(out bool parsed) && parsed;

    private static int? ReadInt(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue(out int parsed) ? parsed : null;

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
