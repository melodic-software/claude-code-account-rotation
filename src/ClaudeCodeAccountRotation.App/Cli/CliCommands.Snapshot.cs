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

        if (running is not var (url, token))
        {
            await stderr.WriteLineAsync("No running leader instance found (instance.url missing or stale). Start the service first.".AsMemory(), cancellationToken);
            return 1;
        }

        Result<CliCommands.CliResponse, string> dashResponse = await CliCommands.SendAsync(
            client,
            url,
            token,
            new CliCommands.CliRequest(HttpMethod.Get, "/api/dashboard", null),
            cancellationToken);
        if (dashResponse.IsFailure || !dashResponse.Value.IsSuccess)
        {
            string message = dashResponse.IsFailure
                ? dashResponse.Error
                : "GET /api/dashboard failed with HTTP " + dashResponse.Value.StatusCode.ToString(CultureInfo.InvariantCulture);
            await stderr.WriteLineAsync(message.AsMemory(), cancellationToken);
            return 1;
        }

        Result<CliCommands.CliResponse, string> statusResponse = await CliCommands.SendAsync(
            client,
            url,
            token,
            new CliCommands.CliRequest(HttpMethod.Get, "/api/status", null),
            cancellationToken);
        if (statusResponse.IsFailure || !statusResponse.Value.IsSuccess)
        {
            string message = statusResponse.IsFailure
                ? statusResponse.Error
                : "GET /api/status failed with HTTP " + statusResponse.Value.StatusCode.ToString(CultureInfo.InvariantCulture);
            await stderr.WriteLineAsync(message.AsMemory(), cancellationToken);
            return 1;
        }

        JsonObject dashboardJson;
        JsonObject statusJson;
        try
        {
            if (JsonNode.Parse(dashResponse.Value.Body) is not JsonObject parsedDash)
            {
                await stderr.WriteLineAsync("GET /api/dashboard did not return a JSON object.".AsMemory(), cancellationToken);
                return 1;
            }

            if (JsonNode.Parse(statusResponse.Value.Body) is not JsonObject parsedStatus)
            {
                await stderr.WriteLineAsync("GET /api/status did not return a JSON object.".AsMemory(), cancellationToken);
                return 1;
            }

            dashboardJson = parsedDash;
            statusJson = parsedStatus;
        }
        catch (JsonException exception)
        {
            await stderr.WriteLineAsync(("Leader returned malformed JSON: " + exception.Message).AsMemory(), cancellationToken);
            return 1;
        }

        SandboxScenario redacted = RedactToScenario(dashboardJson, statusJson);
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

    internal static SandboxScenario RedactToScenario(JsonObject dashboard, JsonObject status, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(dashboard);
        ArgumentNullException.ThrowIfNull(status);

        DateTimeOffset capturedAt = ReadInstant(dashboard, "capturedAt") ?? (clock ?? TimeProvider.System).GetUtcNow();
        Dictionary<string, string> emailMap = BuildEmailMap(dashboard, status);
        Dictionary<string, string> orgMap = BuildOrganizationMap(dashboard);
        Dictionary<string, string> rolePrefixMap = BuildRolePrefixMap(dashboard);
        Dictionary<string, string> customProfileMap = new(StringComparer.OrdinalIgnoreCase);
        string? rawCatalogOrg = dashboard["laneCatalog"] is JsonObject rawCatalogObj
            ? JsonText.NonBlank(rawCatalogObj, "organization")
            : null;
        string primaryOrg = rawCatalogOrg is not null && orgMap.TryGetValue(rawCatalogOrg, out string? mappedCatalogOrg)
            ? mappedCatalogOrg
            : orgMap.Values.FirstOrDefault() ?? SandboxScenario.DefaultOrganization;

        string localMachineId = "machine-01";
        string localMachineLabel = "machine-01";
        string localSide = JsonText.NonBlank(status, "localSide") ?? JsonText.NonBlank(dashboard, "localSide") ?? "local";

        Dictionary<string, List<string>> secondaryHoldersByEmail = CollectSecondaryHolders(status, localSide);
        List<SandboxAccountScenario> accounts = [];
        List<SandboxBrowserProfileScenario> browserProfiles = [];
        HashSet<string> seenProfiles = new(StringComparer.OrdinalIgnoreCase);

        if (dashboard["accounts"] is JsonArray rawAccounts)
        {
            foreach (JsonObject card in rawAccounts.OfType<JsonObject>())
            {
                string? rawEmail = JsonText.NonBlank(card, "email");
                if (rawEmail is null || !emailMap.TryGetValue(rawEmail, out string? anonEmail))
                {
                    continue;
                }

                string alias = anonEmail[..anonEmail.IndexOf('@', StringComparison.Ordinal)];
                bool isLive = ReadBool(card, "isLive");
                bool hasCredentials = ReadBool(card, "hasCredentials");
                var rosterObj = card["roster"] as JsonObject;
                string? browser = SanitizeBrowserFamily(rosterObj is null ? null : JsonText.NonBlank(rosterObj, "browser"));
                string? profileDir = SanitizeProfileDirectory(rosterObj is null ? null : JsonText.NonBlank(rosterObj, "browserProfileDirectory"), customProfileMap);
                bool paused = rosterObj is not null && ReadBool(rosterObj, "paused");
                bool hasConsoleKey = rosterObj is not null && JsonText.NonBlank(rosterObj, "consoleApiKeySetOn") is not null;
                bool hasCiToken = rosterObj is not null && JsonText.NonBlank(rosterObj, "ciTokenStoredOn") is not null;
                bool costConfirmed = rosterObj is not null && JsonText.NonBlank(rosterObj, "costSettingsConfirmedOn") is not null;
                int? resetDay = rosterObj is null ? null : ReadInt(rosterObj, "apiCreditResetDay");

                List<SandboxUsageWindowScenario> windows = ExtractUsageWindows(card["usage"] as JsonObject);
                List<SandboxCiRoleScenario> ciRoles = ExtractCiRoles(rosterObj?["ciRoles"] as JsonArray, orgMap, rolePrefixMap, primaryOrg);
                List<string>? extraHolders = secondaryHoldersByEmail.TryGetValue(rawEmail, out List<string>? foundHolders) && foundHolders.Count > 0
                    ? foundHolders
                    : null;

                accounts.Add(new SandboxAccountScenario(
                    anonEmail,
                    alias,
                    isLive,
                    hasCredentials,
                    browser,
                    profileDir,
                    paused,
                    windows,
                    ciRoles,
                    hasConsoleKey,
                    hasCiToken,
                    costConfirmed,
                    resetDay,
                    extraHolders));

                if (browser is not null && profileDir is not null && seenProfiles.Add(browser + "::" + profileDir))
                {
                    browserProfiles.Add(new SandboxBrowserProfileScenario(browser, profileDir, profileDir, anonEmail));
                }
            }
        }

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

        JsonObject laneCatalog = BuildRedactedLaneCatalog(dashboard["laneCatalog"] as JsonObject, accounts, rolePrefixMap, primaryOrg);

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
            browserProfiles,
            new SandboxFaultState());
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

    private static Dictionary<string, string> BuildOrganizationMap(JsonObject dashboard)
    {
        SortedSet<string> orgs = new(StringComparer.OrdinalIgnoreCase);
        if (dashboard["laneCatalog"] is JsonObject catalog && JsonText.NonBlank(catalog, "organization") is string catalogOrg)
        {
            orgs.Add(catalogOrg);
        }

        if (dashboard["accounts"] is JsonArray accounts)
        {
            foreach (JsonObject card in accounts.OfType<JsonObject>())
            {
                if (card["roster"] is JsonObject roster && roster["ciRoles"] is JsonArray roles)
                {
                    foreach (JsonObject role in roles.OfType<JsonObject>())
                    {
                        if (JsonText.NonBlank(role, "organization") is string org)
                        {
                            orgs.Add(org);
                        }
                    }
                }
            }
        }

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
        SortedSet<string> prefixes = new(StringComparer.OrdinalIgnoreCase);
        if (dashboard["laneCatalog"] is JsonObject catalog && catalog["roles"] is JsonArray catalogRoles)
        {
            foreach (JsonObject role in catalogRoles.OfType<JsonObject>())
            {
                if (JsonText.NonBlank(role, "prefix") is string prefix)
                {
                    prefixes.Add(prefix.Trim());
                }
            }
        }

        if (dashboard["accounts"] is JsonArray accounts)
        {
            foreach (JsonObject card in accounts.OfType<JsonObject>())
            {
                if (card["roster"] is JsonObject roster && roster["ciRoles"] is JsonArray roles)
                {
                    foreach (JsonObject role in roles.OfType<JsonObject>())
                    {
                        if (JsonText.NonBlank(role, "prefix") is string prefix)
                        {
                            prefixes.Add(prefix.Trim());
                        }
                    }
                }
            }
        }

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
        JsonArray roles = [];
        HashSet<string> added = new(StringComparer.OrdinalIgnoreCase);

        if (rawCatalog?["roles"] is JsonArray rawRoles)
        {
            foreach (JsonObject role in rawRoles.OfType<JsonObject>())
            {
                string? rawPrefix = JsonText.NonBlank(role, "prefix")?.Trim();
                if (rawPrefix is null)
                {
                    continue;
                }

                string prefix = rolePrefixMap.TryGetValue(rawPrefix, out string? mappedPrefix)
                    ? mappedPrefix
                    : "ROLE_00";
                if (!added.Add(prefix))
                {
                    continue;
                }

                bool keyed = ReadBool(role, "keyed");
                string? rawCategory = JsonText.NonBlank(role, "category")?.Trim();
                string defaultCategory = keyed ? "pr-pipeline" : "review";
                string category = rawCategory is not null && _knownLaneCategories.Contains(rawCategory)
                    ? rawCategory.ToLowerInvariant()
                    : defaultCategory;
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
                        ["workflow"] = id + ".yml",
                        ["launcher"] = keyed ? "run-claude-cli" : "claude-code-action",
                        ["currentSecrets"] = keyed ? new JsonArray(tokenSecret, keySecret) : new JsonArray(tokenSecret),
                    }),
                });
            }
        }

        foreach (SandboxCiRoleScenario role in accounts.SelectMany(static a => a.CiRoles))
        {
            if (string.IsNullOrWhiteSpace(role.Prefix) || !added.Add(role.Prefix))
            {
                continue;
            }

            string id = role.Prefix.ToLowerInvariant().Replace('_', '-');
            string tokenSecret = role.Prefix + "_" + CiRole.TokenSuffix;
            string keySecret = role.Prefix + "_" + CiRole.KeySuffix;
            roles.Add(new JsonObject
            {
                ["id"] = id,
                ["secretPrefix"] = role.Prefix,
                ["tokenSecret"] = tokenSecret,
                ["keySecret"] = keySecret,
                ["keyed"] = role.Keyed,
                ["category"] = role.Keyed ? "pr-pipeline" : "review",
                ["lanes"] = new JsonArray(new JsonObject
                {
                    ["id"] = id + "-lane",
                    ["workflow"] = id + ".yml",
                    ["launcher"] = role.Keyed ? "run-claude-cli" : "claude-code-action",
                    ["currentSecrets"] = role.Keyed ? new JsonArray(tokenSecret, keySecret) : new JsonArray(tokenSecret),
                }),
            });
        }

        return new JsonObject
        {
            ["version"] = 1,
            ["org"] = primaryOrg,
            ["roles"] = roles,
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
