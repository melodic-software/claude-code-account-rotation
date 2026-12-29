using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.App.Configuration;

internal static class ConfigurationFile
{
    private const double MaxRefreshLockWaitSeconds = 86_400;

    public static async Task<Result<ClaudeCodeAccountRotationConfiguration, string>> LoadOrCreateAsync(
        string path,
        ClaudeCodeAccountRotationConfiguration defaults,
        CancellationToken cancellationToken,
        Action<string>? onNotice = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(defaults);
        string fullPath = Path.GetFullPath(path);

        if (!File.Exists(fullPath))
        {
            Result<JsonObject, string> template = ReadTemplate();
            if (template.IsFailure)
            {
                return Result<ClaudeCodeAccountRotationConfiguration, string>.Failure(template.Error);
            }

            ClaudeCodeAccountRotationConfiguration resolved = Merge(defaults, template.Value);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            await AtomicJsonFile.WriteAsync(fullPath, ToJson(resolved), cancellationToken);
            return Result<ClaudeCodeAccountRotationConfiguration, string>.Success(resolved);
        }

        Result<ClaudeCodeAccountRotationConfiguration, string> Refused(string problem) =>
            Result<ClaudeCodeAccountRotationConfiguration, string>.Failure("the configuration file " + fullPath + problem);

        JsonObject raw;
        try
        {
            var node = JsonNode.Parse(await SharedFileReader.ReadAllBytesAsync(fullPath, cancellationToken), documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (node is not JsonObject parsed)
            {
                return Refused(" is not a JSON object");
            }

            raw = parsed;
        }
        catch (JsonException exception)
        {
            return Refused(" could not be parsed: " + exception.Message);
        }

        if (ShapeProblem(raw) is string problem)
        {
            return Refused(problem);
        }

        if (raw.TryGetPropertyValue("travelReserve", out JsonNode? topLevelReserve) && topLevelReserve is not null)
        {
            onNotice?.Invoke("Ignoring deprecated travelReserve configuration; peer-to-peer mode replaces travel reserve.");
        }

        Result<Core.Fleet.MachineConfiguration?, string> machine = FleetConfigurationParser.ParseMachine(raw, onNotice);
        if (machine.IsFailure)
        {
            return Refused(" has invalid machine: " + machine.Error);
        }

        Result<List<Core.Fleet.RemotePeerConfiguration>?, string> remotePeers = FleetConfigurationParser.ParseRemotePeers(raw);
        if (remotePeers.IsFailure)
        {
            return Refused(" has invalid remotePeers: " + remotePeers.Error);
        }

        return Result<ClaudeCodeAccountRotationConfiguration, string>.Success(Merge(defaults, raw) with
        {
            Machine = machine.Value ?? defaults.Machine,
            RemotePeers = remotePeers.Value ?? defaults.RemotePeers,
        });
    }

    private static string? ShapeProblem(JsonObject raw)
    {
        (string Property, Func<JsonNode, bool> IsValid, string Expected)[] shapes =
        [
            ("laneRepositories", IsStringArray, "an array of owner/name strings"),
            ("extraTokenSecrets", IsStringArray, "an array of secret names"),
            ("tokenOnlyRolePrefixes", IsStringArray, "an array of role prefixes"),
            ("laneCatalog", static node => LaneCatalog(node) is not null, "an object with repository and path strings (and an optional ref string)"),
            ("apiKeyAutoRotation", static node => ApiKeyAutoRotation(node) is not null, "an object with an optional enabled boolean and pollIntervalMinutes integer"),
            ("refreshLockWaitSeconds", _ => Number(raw, "refreshLockWaitSeconds") is not (< 0 or > MaxRefreshLockWaitSeconds), $"between 0 and {MaxRefreshLockWaitSeconds}"),
            ("admittedSubscriptionTiers", IsStringArray, "an array of strings"),
            ("admittedRateLimitTiers", IsStringArray, "an array of strings"),
            ("observability", static node => ParseObservability(node) is not null, "an object with valid retention/export fields"),
            ("ciAutomation", static node => ParseCiAutomation(node) is not null, "an object with valid automation policy fields"),
            ("localAutomation", static node => ParseLocalAutomation(node) is not null, "an object with valid local automation policy fields"),
            ("ui", static node => ParseUiPreferences(node) is not null, "an object with valid UI preference fields"),
        ];
        foreach ((string property, Func<JsonNode, bool> isValid, string expected) in shapes)
        {
            if (raw[property] is JsonNode node && !isValid(node))
            {
                return " has " + property + " that is not " + expected;
            }
        }

        return null;
    }

    private static Result<JsonObject, string> ReadTemplate()
    {
        try
        {
            if (JsonNode.Parse(EmbeddedConfigTemplate.Json) is not JsonObject template)
            {
                return Result<JsonObject, string>.Failure("the embedded configuration template is not a JSON object");
            }

            return Result<JsonObject, string>.Success(template);
        }
        catch (JsonException exception)
        {
            return Result<JsonObject, string>.Failure("the embedded configuration template could not be parsed: " + exception.Message);
        }
    }

    private static JsonObject ToJson(ClaudeCodeAccountRotationConfiguration configuration) => new()
    {
        ["liveConfigDirectory"] = configuration.LiveConfigDirectory,
        ["stateFilePath"] = configuration.StateFilePath,
        ["profilesRoot"] = configuration.ProfilesRoot,
        ["appDataDirectory"] = configuration.AppDataDirectory,
        ["listenPort"] = configuration.ListenPort,
        ["refreshLockWaitSeconds"] = configuration.RefreshLockWaitBound.TotalSeconds,
        ["claudeExecutable"] = configuration.ClaudeExecutable,
        ["userAgentProductToken"] = configuration.UserAgentProductToken,
        ["browserExecutables"] = BrowserExecutablesToJson(configuration.BrowserExecutables),
        ["store"] = new JsonObject { ["shared"] = configuration.SharedStore },
        ["role"] = RoleName(configuration.Role),
        ["mailbox"] = configuration.Mailbox,
        ["peers"] = PeersToJson(configuration.Peers),
        ["remoteControlTask"] = configuration.RemoteControlTask,
        ["laneRepositories"] = StringArrayToJson(configuration.LaneRepositories),
        ["laneCatalog"] = configuration.LaneCatalog is LaneCatalogSource source
            ? new JsonObject { ["repository"] = source.Repository, ["path"] = source.Path, ["ref"] = source.Ref }
            : null,
        ["extraTokenSecrets"] = StringArrayToJson(configuration.ExtraTokenSecrets),
        ["tokenOnlyRolePrefixes"] = StringArrayToJson(configuration.TokenOnlyRolePrefixes),
        ["apiKeyAutoRotation"] = configuration.ApiKeyAutoRotation is ApiKeyAutoRotationConfiguration autoRotation
            ? new JsonObject
            {
                ["enabled"] = autoRotation.Enabled,
                ["pollIntervalMinutes"] = autoRotation.PollIntervalMinutes,
            }
            : null,
        ["admittedSubscriptionTiers"] = StringArrayToJson(configuration.AdmittedSubscriptionTiers),
        ["admittedRateLimitTiers"] = StringArrayToJson(configuration.AdmittedRateLimitTiers),
        ["machine"] = FleetConfigurationParser.ToJson(configuration.Machine),
        ["remotePeers"] = FleetConfigurationParser.ToJson(configuration.RemotePeers),
        ["observability"] = configuration.Observability is ObservabilityOptions obs
            ? new JsonObject
            {
                ["logMaxFileBytes"] = obs.LogMaxFileBytes,
                ["logMaxFiles"] = obs.LogMaxFiles,
                ["diagnosticsRingCapacity"] = obs.DiagnosticsRingCapacity,
                ["otlpEndpoint"] = obs.OtlpEndpoint,
                ["hashAccountEmailsInMetrics"] = obs.HashAccountEmailsInMetrics,
            }
            : null,
        ["ciAutomation"] = configuration.CiAutomation is CiAutomationOptions ci ? ToJson(ci) : null,
        ["localAutomation"] = configuration.LocalAutomation is LocalAutomationOptions local ? ToJson(local) : null,
        ["leaderInstanceFile"] = configuration.LeaderInstanceFile,
        ["usageStateDirectory"] = configuration.UsageStateDirectory,
        ["ui"] = configuration.Ui is UiPreferencesOptions ui
            ? new JsonObject
            {
                ["preset"] = ui.Preset,
                ["mode"] = ui.Mode,
                ["accentHue"] = ui.AccentHue,
                ["shell"] = ui.Shell,
                ["density"] = ui.Density,
                ["typography"] = ui.Typography,
                ["radiusLg"] = ui.RadiusLg,
            }
            : null,
    };

    internal static JsonObject ToJson(CiAutomationOptions ci) => new()
    {
        ["apiKeyAutoRotationEnabled"] = ci.ApiKeyAutoRotationEnabled,
        ["oauthCiAutoRotationEnabled"] = ci.OAuthCiAutoRotationEnabled,
        ["rotateThresholdPercent"] = ci.RotateThresholdPercent,
        ["fiveHourThresholdPercent"] = ci.FiveHourThresholdPercent,
        ["sevenDayThresholdPercent"] = ci.SevenDayThresholdPercent,
        ["allowOverlapFallback"] = ci.AllowOverlapFallback,
        ["overlapMaxUsedPercent"] = ci.OverlapMaxUsedPercent,
        ["activeRefreshEnabled"] = ci.ActiveRefreshEnabled,
        ["statuslineFailoverEnabled"] = ci.StatuslineFailoverEnabled,
        ["activeRefreshIntervalMinutes"] = ci.ActiveRefreshIntervalMinutes,
        ["requeueLimitFailedRuns"] = ci.RequeueLimitFailedRuns,
        ["avoidLocalLiveHolders"] = ci.AvoidLocalLiveHolders,
        ["staleThresholdMinutes"] = ci.StaleThresholdMinutes,
        ["burnNowWindowHours"] = ci.BurnNowWindowHours,
        ["webhookUrl"] = ci.WebhookEndpoint,
        ["allowMcpSmartRotate"] = ci.AllowMcpSmartRotate,
    };

    internal static JsonObject ToJson(LocalAutomationOptions local) => new()
    {
        ["enabled"] = local.Enabled,
        ["fiveHourThresholdPercent"] = local.FiveHourThresholdPercent,
        ["sevenDayThresholdPercent"] = local.SevenDayThresholdPercent,
        ["admitFiveHourMaxPercent"] = local.AdmitFiveHourMaxPercent,
        ["admitSevenDayMaxPercent"] = local.AdmitSevenDayMaxPercent,
        ["activeRefreshIntervalMinutes"] = local.ActiveRefreshIntervalMinutes,
        ["cooldownMinutes"] = local.CooldownMinutes,
        ["includeRemotePeers"] = local.IncludeRemotePeers,
        ["allowMcpLocalSwitch"] = local.AllowMcpLocalSwitch,
        ["allowMcpPolicyUpdates"] = local.AllowMcpPolicyUpdates,
    };

    private static JsonArray PeersToJson(IReadOnlyList<PeerConfiguration>? peers)
    {
        JsonArray json = [];
        foreach (PeerConfiguration peer in peers ?? [])
        {
            json.Add(new JsonObject
            {
                ["side"] = peer.Side.Value,
                ["baseAddress"] = peer.BaseAddress.ToString(),
                ["storePathFromPeer"] = peer.StorePathFromPeer,
                ["distribution"] = peer.Distribution,
                ["user"] = peer.User,
                ["configPath"] = peer.ConfigPath,
                ["launch"] = peer.Launch is null ? null : new JsonObject
                {
                    ["distribution"] = peer.Launch.Distribution,
                    ["user"] = peer.Launch.User,
                    ["executablePath"] = peer.Launch.ExecutablePath,
                    ["port"] = peer.Launch.Port,
                    ["configPath"] = peer.Launch.ConfigPath,
                },
            });
        }

        return json;
    }

    private static string RoleName(RotationRole role) => role == RotationRole.Follower ? "follower" : "leader";

    private static JsonObject BrowserExecutablesToJson(IReadOnlyDictionary<string, string> executables)
    {
        JsonObject json = [];
        foreach ((string browser, string path) in executables)
        {
            json[browser] = path;
        }

        return json;
    }

    private static ClaudeCodeAccountRotationConfiguration Merge(ClaudeCodeAccountRotationConfiguration defaults, JsonObject raw)
    {
        string? configuredLive = Text(raw, "liveConfigDirectory");
        string liveConfigDirectory = configuredLive ?? defaults.LiveConfigDirectory;
        string stateFilePath = Text(raw, "stateFilePath")
            ?? (configuredLive is null
                ? defaults.StateFilePath
                : Path.Combine(liveConfigDirectory, ".claude.json"));
        return new ClaudeCodeAccountRotationConfiguration(
            liveConfigDirectory,
            stateFilePath,
            Text(raw, "profilesRoot") ?? defaults.ProfilesRoot,
            Text(raw, "appDataDirectory") ?? defaults.AppDataDirectory,
            ConfigurationDefaults.TeePathFor(liveConfigDirectory),
            Number(raw, "listenPort") is double port ? (int)port : defaults.ListenPort,
            Number(raw, "refreshLockWaitSeconds") is double seconds ? TimeSpan.FromSeconds(seconds) : defaults.RefreshLockWaitBound,
            Text(raw, "claudeExecutable") ?? defaults.ClaudeExecutable,
            Text(raw, "userAgentProductToken") ?? defaults.UserAgentProductToken,
            BrowserExecutables(raw) ?? defaults.BrowserExecutables,
            SharedStore(raw) ?? defaults.SharedStore,
            Role(raw) ?? defaults.Role,
            Text(raw, "mailbox") ?? defaults.Mailbox,
            Peers(raw) ?? defaults.Peers,
            raw.ContainsKey("remoteControlTask") ? Text(raw, "remoteControlTask") : defaults.RemoteControlTask,
            LaneRepositories(raw) ?? defaults.LaneRepositories,
            raw["laneCatalog"] is JsonNode catalog ? LaneCatalog(catalog) : defaults.LaneCatalog,
            TrimmedStringList(raw, "extraTokenSecrets") ?? defaults.ExtraTokenSecrets,
            raw["apiKeyAutoRotation"] is JsonNode autoRotation ? ApiKeyAutoRotation(autoRotation) : defaults.ApiKeyAutoRotation,
            RawStringList(raw, "admittedSubscriptionTiers") ?? defaults.AdmittedSubscriptionTiers,
            RawStringList(raw, "admittedRateLimitTiers") ?? defaults.AdmittedRateLimitTiers,
            Observability: raw["observability"] is JsonNode obsNode ? ParseObservability(obsNode) : defaults.Observability,
            CiAutomation: raw["ciAutomation"] is JsonNode ciNode ? ParseCiAutomation(ciNode) : defaults.CiAutomation,
            Ui: raw["ui"] is JsonNode uiNode ? ParseUiPreferences(uiNode) : defaults.Ui,
            TokenOnlyRolePrefixes: TrimmedRawStringList(raw, "tokenOnlyRolePrefixes") ?? defaults.TokenOnlyRolePrefixes,
            LocalAutomation: raw["localAutomation"] is JsonNode localNode ? ParseLocalAutomation(localNode) : defaults.LocalAutomation,
            LeaderInstanceFile: Text(raw, "leaderInstanceFile") ?? defaults.LeaderInstanceFile,
            UsageStateDirectory: Text(raw, "usageStateDirectory") ?? defaults.UsageStateDirectory);
    }

    private static bool IsStringArray(JsonNode node) =>
        node is JsonArray entries && !entries.Any(static entry => entry?.GetValueKind() != JsonValueKind.String);

    private static List<string>? RawStringList(JsonObject raw, string key) =>
        raw[key] is JsonArray entries
            ? [.. entries.Select(static entry => entry!.GetValue<string>())]
            : null;

    private static List<string>? TrimmedStringList(JsonObject raw, string key) =>
        raw[key] is JsonArray entries
            ? [.. entries.Select(static entry => entry!.GetValue<string>().Trim()).Where(static text => text.Length > 0)]
            : null;

    private static List<string>? TrimmedRawStringList(JsonObject raw, string key) =>
        raw[key] is JsonArray entries
            ? [.. entries.Select(static entry => entry!.GetValue<string>().Trim())]
            : null;

    private static JsonArray? StringArrayToJson(IReadOnlyList<string>? values) =>
        values is null ? null : new JsonArray([.. values.Select(static value => (JsonNode)value)]);

    private static ApiKeyAutoRotationConfiguration? ApiKeyAutoRotation(JsonNode node)
    {
        if (node is not JsonObject settings)
        {
            return null;
        }

        bool enabled = false;
        if (settings.TryGetPropertyValue("enabled", out JsonNode? enabledNode) && enabledNode is not null)
        {
            if (enabledNode is not JsonValue enabledValue || !enabledValue.TryGetValue(out bool parsedEnabled))
            {
                return null;
            }

            enabled = parsedEnabled;
        }

        int pollMinutes = ApiKeyAutoRotationConfiguration.DefaultPollIntervalMinutes;
        if (settings.TryGetPropertyValue("pollIntervalMinutes", out JsonNode? pollNode) && pollNode is not null)
        {
            if (pollNode is not JsonValue pollValue || !pollValue.TryGetValue(out int parsedMinutes))
            {
                return null;
            }

            pollMinutes = parsedMinutes;
        }

        return new ApiKeyAutoRotationConfiguration(enabled, pollMinutes);
    }

    private static ObservabilityOptions? ParseObservability(JsonNode node)
    {
        if (node is not JsonObject settings)
        {
            return null;
        }

        if (!TryOptionalInt64(settings, "logMaxFileBytes", ObservabilityOptions.DefaultLogMaxFileBytes, out long maxBytes)
            || !TryOptionalInt32(settings, "logMaxFiles", ObservabilityOptions.DefaultLogMaxFiles, out int maxFiles)
            || !TryOptionalInt32(settings, "diagnosticsRingCapacity", ObservabilityOptions.DefaultDiagnosticsRingCapacity, out int ringCapacity)
            || !TryOptionalNullableString(settings, "otlpEndpoint", defaultValue: null, out string? otlpEndpoint)
            || !TryOptionalBool(settings, "hashAccountEmailsInMetrics", defaultValue: true, out bool hashEmails))
        {
            return null;
        }

        return new ObservabilityOptions(
            maxBytes,
            maxFiles,
            ringCapacity,
            string.IsNullOrWhiteSpace(otlpEndpoint) ? null : otlpEndpoint.Trim(),
            hashEmails);
    }

    internal static CiAutomationOptions? ParseCiAutomation(JsonNode node)
    {
        if (node is not JsonObject settings)
        {
            return null;
        }

        if (!TryOptionalBool(settings, "apiKeyAutoRotationEnabled", defaultValue: false, out bool apiKeyAuto)
            || !TryOptionalBool(settings, "oauthCiAutoRotationEnabled", defaultValue: false, out bool oauthAuto)
            || !TryOptionalInt32(settings, "rotateThresholdPercent", CiAutomationOptions.DefaultRotateThresholdPercent, out int threshold)
            || !TryOptionalNullableInt32(settings, "fiveHourThresholdPercent", defaultValue: null, out int? fiveHourThreshold)
            || !TryOptionalNullableInt32(settings, "sevenDayThresholdPercent", defaultValue: null, out int? sevenDayThreshold)
            || !TryOptionalBool(settings, "allowOverlapFallback", defaultValue: false, out bool allowOverlapFallback)
            || !TryOptionalInt32(settings, "overlapMaxUsedPercent", CiAutomationOptions.DefaultOverlapMaxUsedPercent, out int overlapMaxUsed)
            || !TryOptionalBool(settings, "activeRefreshEnabled", defaultValue: false, out bool activeRefreshEnabled)
            || !TryOptionalBool(settings, "statuslineFailoverEnabled", CiAutomationOptions.Default.StatuslineFailoverEnabled, out bool statuslineFailoverEnabled)
            || !TryOptionalInt32(settings, "activeRefreshIntervalMinutes", CiAutomationOptions.DefaultActiveRefreshIntervalMinutes, out int activeRefreshMinutes)
            || !TryOptionalBool(settings, "requeueLimitFailedRuns", defaultValue: true, out bool requeue)
            || !TryOptionalBool(settings, "avoidLocalLiveHolders", defaultValue: true, out bool avoidLocal)
            || !TryOptionalInt32(settings, "staleThresholdMinutes", CiAutomationOptions.DefaultStaleThresholdMinutes, out int staleMinutes)
            || !TryOptionalInt32(settings, "burnNowWindowHours", CiAutomationOptions.DefaultBurnNowWindowHours, out int burnHours)
            || !TryOptionalNullableString(settings, "webhookUrl", defaultValue: null, out string? webhookUrl)
            || !TryOptionalBool(settings, "allowMcpSmartRotate", defaultValue: false, out bool allowMcpSmartRotate))
        {
            return null;
        }

        return new CiAutomationOptions(
            apiKeyAuto,
            oauthAuto,
            threshold,
            requeue,
            avoidLocal,
            staleMinutes,
            burnHours,
            string.IsNullOrWhiteSpace(webhookUrl) ? null : webhookUrl.Trim(),
            allowMcpSmartRotate,
            fiveHourThreshold,
            sevenDayThreshold,
            allowOverlapFallback,
            overlapMaxUsed,
            activeRefreshEnabled,
            activeRefreshMinutes,
            statuslineFailoverEnabled);
    }

    internal static LocalAutomationOptions? ParseLocalAutomation(JsonNode node)
    {
        if (node is not JsonObject settings)
        {
            return null;
        }

        if (!TryOptionalBool(settings, "enabled", defaultValue: false, out bool enabled)
            || !TryOptionalInt32(settings, "fiveHourThresholdPercent", LocalAutomationOptions.DefaultFiveHourThresholdPercent, out int fiveHourThreshold)
            || !TryOptionalInt32(settings, "sevenDayThresholdPercent", LocalAutomationOptions.DefaultSevenDayThresholdPercent, out int sevenDayThreshold)
            || !TryOptionalNullableInt32(settings, "admitFiveHourMaxPercent", defaultValue: null, out int? admitFiveHourMax)
            || !TryOptionalNullableInt32(settings, "admitSevenDayMaxPercent", defaultValue: null, out int? admitSevenDayMax)
            || !TryOptionalInt32(settings, "activeRefreshIntervalMinutes", LocalAutomationOptions.DefaultActiveRefreshIntervalMinutes, out int activeRefreshMinutes)
            || !TryOptionalInt32(settings, "cooldownMinutes", LocalAutomationOptions.DefaultCooldownMinutes, out int cooldownMinutes)
            || !TryOptionalBool(settings, "includeRemotePeers", LocalAutomationOptions.Default.IncludeRemotePeers, out bool includeRemotePeers)
            || !TryOptionalBool(settings, "allowMcpLocalSwitch", defaultValue: false, out bool allowMcpLocalSwitch)
            || !TryOptionalBool(settings, "allowMcpPolicyUpdates", defaultValue: false, out bool allowMcpPolicyUpdates))
        {
            return null;
        }

        return new LocalAutomationOptions(
            enabled,
            fiveHourThreshold,
            sevenDayThreshold,
            activeRefreshMinutes,
            cooldownMinutes,
            includeRemotePeers,
            allowMcpLocalSwitch,
            allowMcpPolicyUpdates,
            admitFiveHourMax,
            admitSevenDayMax);
    }

    private static bool TryOptionalNullableInt32(JsonObject obj, string key, int? defaultValue, out int? value)
    {
        value = defaultValue;
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            return true;
        }

        if (node is JsonValue jsonValue && jsonValue.TryGetValue(out int parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }

    private static UiPreferencesOptions? ParseUiPreferences(JsonNode node)
    {
        if (node is not JsonObject settings)
        {
            return null;
        }

        if (!TryOptionalString(settings, "preset", UiPreferencesOptions.DefaultPreset, out string preset)
            || !TryOptionalString(settings, "mode", UiPreferencesOptions.DefaultMode, out string mode)
            || !TryOptionalInt32(settings, "accentHue", UiPreferencesOptions.DefaultAccentHue, out int accentHue)
            || !TryOptionalString(settings, "shell", UiPreferencesOptions.DefaultShell, out string shell)
            || !TryOptionalString(settings, "density", UiPreferencesOptions.DefaultDensity, out string density)
            || !TryOptionalString(settings, "typography", UiPreferencesOptions.DefaultTypography, out string typography)
            || !TryOptionalInt32(settings, "radiusLg", UiPreferencesOptions.DefaultRadiusLg, out int radiusLg))
        {
            return null;
        }

        return new UiPreferencesOptions(
            preset.Trim().ToLowerInvariant(),
            mode.Trim().ToLowerInvariant(),
            accentHue,
            shell.Trim().ToLowerInvariant(),
            density.Trim().ToLowerInvariant(),
            typography.Trim().ToLowerInvariant(),
            radiusLg);
    }

    private static bool TryOptionalBool(JsonObject obj, string key, bool defaultValue, out bool value)
    {
        value = defaultValue;
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            return true;
        }

        return node is JsonValue jsonValue && jsonValue.TryGetValue(out value);
    }

    private static bool TryOptionalInt32(JsonObject obj, string key, int defaultValue, out int value)
    {
        value = defaultValue;
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            return true;
        }

        return node is JsonValue jsonValue && jsonValue.TryGetValue(out value);
    }

    private static bool TryOptionalInt64(JsonObject obj, string key, long defaultValue, out long value)
    {
        value = defaultValue;
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            return true;
        }

        return node is JsonValue jsonValue && jsonValue.TryGetValue(out value);
    }

    private static bool TryOptionalString(JsonObject obj, string key, string defaultValue, out string value)
    {
        value = defaultValue;
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            return true;
        }

        if (node is JsonValue jsonValue && jsonValue.TryGetValue(out string? parsed) && !string.IsNullOrWhiteSpace(parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }

    private static bool TryOptionalNullableString(JsonObject obj, string key, string? defaultValue, out string? value)
    {
        value = defaultValue;
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            return true;
        }

        return node is JsonValue jsonValue && jsonValue.TryGetValue(out value);
    }

    private static LaneCatalogSource? LaneCatalog(JsonNode node)
    {
        if (node is not JsonObject source
            || source["repository"] is not JsonValue repository || !repository.TryGetValue(out string? repositoryText)
            || source["path"] is not JsonValue path || !path.TryGetValue(out string? pathText)
            || (source["ref"] is not null && !(source["ref"] is JsonValue reference && reference.TryGetValue(out string? _))))
        {
            return null;
        }

        string? refText = source["ref"]?.GetValue<string>().Trim();
        return new LaneCatalogSource(
            repositoryText.Trim(),
            pathText.Trim(),
            string.IsNullOrEmpty(refText) ? null : refText);
    }

    private static List<string>? LaneRepositories(JsonObject raw) => TrimmedStringList(raw, "laneRepositories");

    private static List<PeerConfiguration>? Peers(JsonObject raw)
    {
        if (raw["peers"] is not JsonArray entries)
        {
            return null;
        }

        List<PeerConfiguration> peers = [];
        foreach (JsonNode? node in entries)
        {
            if (node is not JsonObject peer
                || Text(peer, "side") is not string side
                || !IsUsableAsPathSegment(side)
                || Text(peer, "baseAddress") is not string address
                || !Uri.TryCreate(address, UriKind.Absolute, out Uri? baseAddress)
                || Text(peer, "storePathFromPeer") is not string storePath)
            {
                continue;
            }

            (string? distribution, string? user) = DistributionAndUser(peer);
            peers.Add(new PeerConfiguration(
                new SideName(side),
                baseAddress,
                storePath,
                Launch(peer),
                distribution,
                user,
                Text(peer, "configPath")));
        }

        return peers;
    }

    private static (string? Distribution, string? User) DistributionAndUser(JsonObject peer)
    {
        string? distribution = Text(peer, "distribution");
        string? user = Text(peer, "user");
        return distribution is not null && user is not null ? (distribution, user) : (null, null);
    }

    private static bool IsUsableAsPathSegment(string side) =>
        !string.IsNullOrWhiteSpace(side)
        && side == side.Trim()
        && side is not ("." or "..")
        && side.AsSpan().IndexOfAny('/', '\\', ':') < 0
        && side.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private static PeerLaunch? Launch(JsonObject peer) =>
        peer["launch"] is JsonObject launch
        && Text(launch, "distribution") is string distribution
        && Text(launch, "user") is string user
        && Text(launch, "executablePath") is string executablePath
        && Number(launch, "port") is double port
            ? new PeerLaunch(distribution, user, executablePath, (int)port, Text(launch, "configPath"))
            : null;

    private static bool? SharedStore(JsonObject raw) =>
        raw["store"] is JsonObject store ? Flag(store, "shared") : null;

    private static RotationRole? Role(JsonObject raw) =>
        Text(raw, "role") is string role && role.Trim().Equals("follower", StringComparison.OrdinalIgnoreCase)
            ? RotationRole.Follower
            : null;

    private static Dictionary<string, string>? BrowserExecutables(JsonObject raw)
    {
        if (raw["browserExecutables"] is not JsonObject overrides)
        {
            return null;
        }

        Dictionary<string, string> executables = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string browser, JsonNode? path) in overrides)
        {
            if (path is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text))
            {
                executables[browser] = text;
            }
        }

        return executables;
    }

    private static string? Text(JsonObject raw, string key) =>
        raw[key] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static double? Number(JsonObject raw, string key) =>
        raw[key] is JsonValue value && value.TryGetValue(out double number) ? number : null;

    private static bool? Flag(JsonObject raw, string key) =>
        raw[key] is JsonValue value && value.TryGetValue(out bool flag) ? flag : null;
}
