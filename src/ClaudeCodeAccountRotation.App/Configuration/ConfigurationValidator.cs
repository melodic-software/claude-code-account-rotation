using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.App.Configuration;

internal static class ConfigurationValidator
{
    private static readonly string[] _syncEnvironmentVariables = ["OneDrive", "OneDriveCommercial", "OneDriveConsumer"];

    private static readonly string[] _syncFolderPrefixes = ["OneDrive", "Dropbox", "Google Drive", "My Drive", "iCloudDrive", "iCloud Drive", "Box"];

    public static Result<Unit, string> Validate(
        ClaudeCodeAccountRotationConfiguration configuration,
        string homeDirectory,
        Func<string, string?> volumeOf,
        Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(homeDirectory);
        ArgumentNullException.ThrowIfNull(volumeOf);
        ArgumentNullException.ThrowIfNull(environment);

        if (SettingsProblem(configuration) is string problem)
        {
            return Failure(problem);
        }

        Result<SubscriptionTierPolicy, string> tierPolicy = SubscriptionTierPolicy.Create(
            configuration.AdmittedSubscriptionTiers,
            configuration.AdmittedRateLimitTiers);
        if (tierPolicy.IsFailure)
        {
            return Failure(tierPolicy.Error);
        }

        Result<Unit, string> fleet = FleetConfigurationParser.Validate(configuration);
        if (fleet.IsFailure)
        {
            return Failure(fleet.Error);
        }

        if (configuration.Role == RotationRole.Follower)
        {
            return ValidateFollower(configuration, volumeOf);
        }

        return ValidateLeader(configuration, homeDirectory, volumeOf, environment);
    }

    private static string? SettingsProblem(ClaudeCodeAccountRotationConfiguration configuration)
    {
        if (configuration.ListenPort is < 1 or > 65535)
        {
            return "listenPort must be between 1 and 65535";
        }

        if (configuration.RemoteControlTask?.IndexOfAny(['\\', '/', '*', '?', '[', ']']) >= 0)
        {
            return "remoteControlTask must be the name of a task in the Task Scheduler root folder, without a path or wildcard (\\ / * ? [ ]): " + configuration.RemoteControlTask;
        }

        if (configuration.LaneRepositories?.FirstOrDefault(static entry => !IsRepositoryName(entry)) is string repository)
        {
            return "laneRepositories entries are written owner/name, as GitHub names a repository: " + repository;
        }

        if (ValidateExtraTokenSecrets(configuration.ExtraTokenSecrets) is string secretError)
        {
            return secretError;
        }

        if (ValidateTokenOnlyRolePrefixes(configuration.TokenOnlyRolePrefixes) is string prefixError)
        {
            return prefixError;
        }

        if (configuration.LaneCatalog is LaneCatalogSource catalog && LaneCatalogProblem(catalog) is string catalogError)
        {
            return catalogError;
        }

        if (configuration.ApiKeyAutoRotation is ApiKeyAutoRotationConfiguration autoRotation
            && autoRotation.PollIntervalMinutes is < ApiKeyAutoRotationConfiguration.MinPollIntervalMinutes or > ApiKeyAutoRotationConfiguration.MaxPollIntervalMinutes)
        {
            return $"apiKeyAutoRotation.pollIntervalMinutes must be between {ApiKeyAutoRotationConfiguration.MinPollIntervalMinutes} and {ApiKeyAutoRotationConfiguration.MaxPollIntervalMinutes}";
        }

        if (ValidateObservability(configuration.Observability) is string obsError)
        {
            return obsError;
        }

        if (ValidateCiAutomation(configuration.CiAutomation) is string ciError)
        {
            return ciError;
        }

        if (ValidateLocalAutomation(configuration.LocalAutomation) is string localError)
        {
            return localError;
        }

        if (ValidateUiPreferences(configuration.Ui) is string uiError)
        {
            return uiError;
        }

        return null;
    }

    private static string? ValidateExtraTokenSecrets(IReadOnlyList<string>? extraTokenSecrets) =>
        (extraTokenSecrets ?? [])
            .FirstOrDefault(static name => CiTokenSecret.Parse(name, null, "octo").IsFailure) is string badSecret
            ? "extraTokenSecrets entries are secret names: letters, digits and underscores, starting with neither a digit nor GITHUB_: " + badSecret
            : null;

    private static string? ValidateTokenOnlyRolePrefixes(IReadOnlyList<string>? prefixes) =>
        (prefixes ?? [])
            .FirstOrDefault(static prefix => string.IsNullOrWhiteSpace(prefix) || CiRole.Parse(prefix, null, null, "octo").IsFailure) is string badPrefix
            ? "tokenOnlyRolePrefixes entries are role prefixes: letters, digits and underscores, starting with neither a digit nor GITHUB_: " + badPrefix
            : null;

    private static string? LaneCatalogProblem(LaneCatalogSource catalog)
    {
        if (!IsRepositoryName(catalog.Repository))
        {
            return "laneCatalog.repository is written owner/name, as GitHub names a repository: " + catalog.Repository;
        }

        if (!SafeSegments(catalog.Path))
        {
            return "laneCatalog.path is a file path in the repository, of letters, digits, '.', '_' and '-' between slashes, with no . or .. part: " + catalog.Path;
        }

        if (catalog.Ref is string reference && (!SafeSegments(reference) || reference.StartsWith('-')))
        {
            return "laneCatalog.ref is a branch, tag or commit of letters, digits, '.', '_', '-' and '/', with no . or .. part: " + reference;
        }

        return null;
    }

    private static Result<Unit, string> ValidateLeader(
        ClaudeCodeAccountRotationConfiguration configuration,
        string homeDirectory,
        Func<string, string?> volumeOf,
        Func<string, string?> environment)
    {
        Result<string, string> liveResult = ForComparison("live config directory", configuration.LiveConfigDirectory);
        Result<string, string> profilesResult = ForComparison("profiles root", configuration.ProfilesRoot);
        Result<string, string> homeResult = ForComparison("home directory", homeDirectory);
        Result<string, string> appDataResult = ForComparison("app data directory", configuration.AppDataDirectory);
        if (liveResult.IsFailure)
        {
            return Failure(liveResult.Error);
        }

        if (profilesResult.IsFailure)
        {
            return Failure(profilesResult.Error);
        }

        if (homeResult.IsFailure)
        {
            return Failure(homeResult.Error);
        }

        if (appDataResult.IsFailure)
        {
            return Failure(appDataResult.Error);
        }

        string live = liveResult.Value;
        string profiles = profilesResult.Value;
        string home = homeResult.Value;
        string appData = appDataResult.Value;

        if (PathComparison.Same(profiles, live) || PathComparison.Contains(profiles, live) || PathComparison.Contains(live, profiles))
        {
            return Failure("the profiles root " + profiles + " must not equal, contain, or sit inside the live config directory " + live);
        }

        if (PathComparison.Same(profiles, home))
        {
            return Failure("the profiles root must be a folder of its own, not the home directory " + home);
        }

        foreach (StoreRoot root in new[]
        {
            new StoreRoot("profiles root", configuration.ProfilesRoot, profiles),
            new StoreRoot("app data directory", configuration.AppDataDirectory, appData),
        })
        {
            if (StoreRootProblem(root, live, home, volumeOf, environment) is string rootError)
            {
                return Failure(rootError);
            }
        }

        return Result<Unit, string>.Success(Unit.Value);
    }

    private sealed record StoreRoot(string Label, string Configured, string Path);

    private static string? StoreRootProblem(
        StoreRoot store,
        string live,
        string home,
        Func<string, string?> volumeOf,
        Func<string, string?> environment)
    {
        (string label, string configured, string root) = store;
        string? liveVolume = volumeOf(live);
        string? rootVolume = volumeOf(root);
        if (!string.Equals(liveVolume, rootVolume, StringComparison.OrdinalIgnoreCase))
        {
            return "the " + label + " " + root + " (volume " + (rootVolume ?? "?") + ") must sit on the same volume as the live config directory " + live + " (volume " + (liveVolume ?? "?") + "): credential pairs are moved by rename, never copied";
        }

        foreach (string variable in _syncEnvironmentVariables)
        {
            if (environment(variable) is string syncRoot && !string.IsNullOrWhiteSpace(syncRoot) && UnderSyncRoot(root, syncRoot))
            {
                return "the " + label + " " + root + " sits under the " + variable + " sync folder " + syncRoot + "; credentials must never be synced";
            }
        }

        if (SyncFolderUnderHome(root, home) is string syncFolder)
        {
            return "the " + label + " " + root + " sits under the " + syncFolder + " folder; credentials must never be synced";
        }

        if (DirectoryLinks.ItselfALink(configured))
        {
            return "the " + label + " is a junction or symbolic link; credentials are not stored through one";
        }

        return null;
    }

    private static Result<Unit, string> ValidateFollower(
        ClaudeCodeAccountRotationConfiguration configuration,
        Func<string, string?> volumeOf)
    {
        // On Windows Path.GetFullPath roots "/mnt/c/..." at the current drive, so the mount check reads the configured
        // spelling as well as the resolved one: https://learn.microsoft.com/dotnet/standard/io/file-path-formats
        Result<DirectoryLinks.CanonicalPath, string> liveCanonical = DirectoryLinks.Canonicalize(configuration.LiveConfigDirectory);
        if (liveCanonical.IsFailure)
        {
            return Failure("the follower's live config directory " + liveCanonical.Error);
        }

        string live = liveCanonical.Value.Path;
        if (UnderWindowsMount(configuration.LiveConfigDirectory) || UnderWindowsMount(live))
        {
            return Failure("the follower's live config directory " + configuration.LiveConfigDirectory + " sits under /mnt/; a follower's live pair must be on its own file system, never on the Windows volume through DrvFs");
        }

        if (liveCanonical.Value.TargetMissing)
        {
            return Failure("the follower's live config directory has a junction or symbolic link whose target is missing");
        }

        Result<string, string> appDataResult = ForComparison("follower's app data directory", configuration.AppDataDirectory);
        if (appDataResult.IsFailure)
        {
            return Failure(appDataResult.Error);
        }

        string appData = appDataResult.Value;
        string? liveVolume = volumeOf(live);
        string? appDataVolume = volumeOf(appData);
        if (!string.Equals(liveVolume, appDataVolume, StringComparison.OrdinalIgnoreCase))
        {
            return Failure("the follower's app data directory " + appData + " (volume " + (appDataVolume ?? "?") + ") must sit on the same volume as its live config directory " + live + " (volume " + (liveVolume ?? "?") + "): the import journal decides after a crash what the live file already holds");
        }

        if (DirectoryLinks.ItselfALink(configuration.AppDataDirectory))
        {
            return Failure("the follower's app data directory is a junction or symbolic link; credentials are not stored through one");
        }

        if (string.IsNullOrWhiteSpace(configuration.Mailbox))
        {
            return Failure("a follower needs a mailbox: the directory on the store's volume it stages from and exports to");
        }

        string mailbox = Normalize(configuration.Mailbox);
        if (!Directory.Exists(mailbox))
        {
            return Failure("the follower's mailbox " + mailbox + " does not exist; the leader creates it in the store under .transit/");
        }

        return IsWritable(mailbox)
            ? Result<Unit, string>.Success(Unit.Value)
            : Failure("the follower's mailbox " + mailbox + " is not writable; the export is the outgoing account's only copy until the leader parks it");
    }

    private static bool UnderWindowsMount(string path) =>
        path.Replace('\\', '/').TrimStart().StartsWith("/mnt/", StringComparison.OrdinalIgnoreCase);

    private static bool IsWritable(string directory)
    {
        string probe = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".probe");
        try
        {
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static string? VolumeOf(string path)
    {
        try
        {
            Result<DirectoryLinks.CanonicalPath, string> canonical = DirectoryLinks.Canonicalize(path);
            if (canonical.IsFailure || canonical.Value.TargetMissing)
            {
                return null;
            }

            string full = canonical.Value.Path;
            if (OperatingSystem.IsWindows())
            {
                return new DriveInfo(full).Name;
            }

            string? owner = null;
            // On Unix, new DriveInfo(path).Name is the path itself, not its mount point:
            // https://github.com/dotnet/runtime/blob/main/src/libraries/System.IO.FileSystem.DriveInfo/src/System/IO/DriveInfo.UnixOrDefault.cs
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                string mount = Path.TrimEndingDirectorySeparator(drive.Name);
                bool owns = mount == "/"
                    || string.Equals(full, mount, StringComparison.Ordinal)
                    || full.StartsWith(mount + Path.DirectorySeparatorChar, StringComparison.Ordinal);
                if (owns && (owner is null || mount.Length > owner.Length))
                {
                    owner = mount;
                }
            }

            return owner;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? SyncFolderUnderHome(string path, string home)
    {
        if (!PathComparison.Contains(home, path))
        {
            return null;
        }

        string firstSegment = path[(home.Length + 1)..].Split(Path.DirectorySeparatorChar, 2)[0];
        return _syncFolderPrefixes.Any(prefix => firstSegment.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            ? firstSegment
            : null;
    }

    private static Result<string, string> ForComparison(string label, string path)
    {
        Result<DirectoryLinks.CanonicalPath, string> canonical = DirectoryLinks.Canonicalize(path);
        if (canonical.IsFailure)
        {
            return Result<string, string>.Failure("the " + label + " " + canonical.Error);
        }

        return canonical.Value.TargetMissing
            ? Result<string, string>.Failure("the " + label + " has a junction or symbolic link whose target is missing")
            : Result<string, string>.Success(canonical.Value.Path);
    }

    private static bool UnderSyncRoot(string root, string syncRoot)
    {
        string lexical = Normalize(syncRoot);
        if (PathComparison.Same(root, lexical) || PathComparison.Contains(lexical, root))
        {
            return true;
        }

        Result<DirectoryLinks.CanonicalPath, string> canonical = DirectoryLinks.Canonicalize(syncRoot);
        return canonical.IsSuccess
            && !canonical.Value.TargetMissing
            && (PathComparison.Same(root, canonical.Value.Path) || PathComparison.Contains(canonical.Value.Path, root));
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsRepositoryName(string repository) =>
        CiTokenSecret.Parse(CiTokenSecret.DefaultName, repository, null).IsSuccess
        && repository.Split('/')[1] is not ("." or "..");

    private static bool SafeSegments(string value) =>
        value.Split('/').All(static part => part.Length > 0 && part is not "." and not ".." && part.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'));

    private static string? ValidateObservability(ObservabilityOptions? options)
    {
        if (options is null)
        {
            return null;
        }

        if (options.LogMaxFileBytes is < ObservabilityOptions.MinLogMaxFileBytes or > ObservabilityOptions.MaxLogMaxFileBytes)
        {
            return $"observability.logMaxFileBytes must be between {ObservabilityOptions.MinLogMaxFileBytes} and {ObservabilityOptions.MaxLogMaxFileBytes}";
        }

        if (options.LogMaxFiles is < ObservabilityOptions.MinLogMaxFiles or > ObservabilityOptions.MaxLogMaxFiles)
        {
            return $"observability.logMaxFiles must be between {ObservabilityOptions.MinLogMaxFiles} and {ObservabilityOptions.MaxLogMaxFiles}";
        }

        if (options.DiagnosticsRingCapacity is < ObservabilityOptions.MinDiagnosticsRingCapacity or > ObservabilityOptions.MaxDiagnosticsRingCapacity)
        {
            return $"observability.diagnosticsRingCapacity must be between {ObservabilityOptions.MinDiagnosticsRingCapacity} and {ObservabilityOptions.MaxDiagnosticsRingCapacity}";
        }

        if (!string.IsNullOrWhiteSpace(options.OtlpEndpoint)
            && !ObservabilityOptions.TryParseOtlpEndpoint(options.OtlpEndpoint, out _))
        {
            return "observability.otlpEndpoint must be an https URL (or http on loopback) without embedded credentials";
        }

        return null;
    }

    internal static string? ValidateCiAutomation(CiAutomationOptions? options)
    {
        if (options is null)
        {
            return null;
        }

        return ValidateCiThresholds(options) ?? ValidateCiSchedules(options);
    }

    private static string? ValidateCiThresholds(CiAutomationOptions options)
    {
        if (options.RotateThresholdPercent is < CiAutomationOptions.MinRotateThresholdPercent or > CiAutomationOptions.MaxRotateThresholdPercent)
        {
            return $"ciAutomation.rotateThresholdPercent must be between {CiAutomationOptions.MinRotateThresholdPercent} and {CiAutomationOptions.MaxRotateThresholdPercent}";
        }

        if (options.FiveHourThresholdPercent is < CiAutomationOptions.MinRotateThresholdPercent or > CiAutomationOptions.MaxRotateThresholdPercent)
        {
            return $"ciAutomation.fiveHourThresholdPercent must be between {CiAutomationOptions.MinRotateThresholdPercent} and {CiAutomationOptions.MaxRotateThresholdPercent}";
        }

        if (options.SevenDayThresholdPercent is < CiAutomationOptions.MinRotateThresholdPercent or > CiAutomationOptions.MaxRotateThresholdPercent)
        {
            return $"ciAutomation.sevenDayThresholdPercent must be between {CiAutomationOptions.MinRotateThresholdPercent} and {CiAutomationOptions.MaxRotateThresholdPercent}";
        }

        if (options.OverlapMaxUsedPercent is < CiAutomationOptions.MinOverlapMaxUsedPercent or > CiAutomationOptions.MaxOverlapMaxUsedPercent)
        {
            return $"ciAutomation.overlapMaxUsedPercent must be between {CiAutomationOptions.MinOverlapMaxUsedPercent} and {CiAutomationOptions.MaxOverlapMaxUsedPercent}";
        }

        return null;
    }

    private static string? ValidateCiSchedules(CiAutomationOptions options)
    {
        if (options.ActiveRefreshIntervalMinutes is < CiAutomationOptions.MinActiveRefreshIntervalMinutes or > CiAutomationOptions.MaxActiveRefreshIntervalMinutes)
        {
            return $"ciAutomation.activeRefreshIntervalMinutes must be between {CiAutomationOptions.MinActiveRefreshIntervalMinutes} and {CiAutomationOptions.MaxActiveRefreshIntervalMinutes}";
        }

        if (options.StaleThresholdMinutes is < CiAutomationOptions.MinStaleThresholdMinutes or > CiAutomationOptions.MaxStaleThresholdMinutes)
        {
            return $"ciAutomation.staleThresholdMinutes must be between {CiAutomationOptions.MinStaleThresholdMinutes} and {CiAutomationOptions.MaxStaleThresholdMinutes}";
        }

        if (options.BurnNowWindowHours is < CiAutomationOptions.MinBurnNowWindowHours or > CiAutomationOptions.MaxBurnNowWindowHours)
        {
            return $"ciAutomation.burnNowWindowHours must be between {CiAutomationOptions.MinBurnNowWindowHours} and {CiAutomationOptions.MaxBurnNowWindowHours}";
        }

        if (!string.IsNullOrWhiteSpace(options.WebhookEndpoint)
            && !CiAutomationOptions.TryParseWebhookUrl(options.WebhookEndpoint, out _))
        {
            return "ciAutomation.webhookUrl must be an https URL (or http on loopback) without embedded credentials";
        }

        return null;
    }

    internal static string? ValidateLocalAutomation(LocalAutomationOptions? options)
    {
        if (options is null)
        {
            return null;
        }

        if (options.FiveHourThresholdPercent is < LocalAutomationOptions.MinThresholdPercent or > LocalAutomationOptions.MaxThresholdPercent)
        {
            return $"localAutomation.fiveHourThresholdPercent must be between {LocalAutomationOptions.MinThresholdPercent} and {LocalAutomationOptions.MaxThresholdPercent}";
        }

        if (options.SevenDayThresholdPercent is < LocalAutomationOptions.MinThresholdPercent or > LocalAutomationOptions.MaxThresholdPercent)
        {
            return $"localAutomation.sevenDayThresholdPercent must be between {LocalAutomationOptions.MinThresholdPercent} and {LocalAutomationOptions.MaxThresholdPercent}";
        }

        if (options.AdmitFiveHourMaxPercent is int admitFiveHour
            && (admitFiveHour < LocalAutomationOptions.MinAdmitPercent || admitFiveHour > options.FiveHourThresholdPercent))
        {
            return $"localAutomation.admitFiveHourMaxPercent must be between {LocalAutomationOptions.MinAdmitPercent} and localAutomation.fiveHourThresholdPercent ({options.FiveHourThresholdPercent})";
        }

        if (options.AdmitSevenDayMaxPercent is int admitSevenDay
            && (admitSevenDay < LocalAutomationOptions.MinAdmitPercent || admitSevenDay > options.SevenDayThresholdPercent))
        {
            return $"localAutomation.admitSevenDayMaxPercent must be between {LocalAutomationOptions.MinAdmitPercent} and localAutomation.sevenDayThresholdPercent ({options.SevenDayThresholdPercent})";
        }

        if (options.ActiveRefreshIntervalMinutes is < LocalAutomationOptions.MinActiveRefreshIntervalMinutes or > LocalAutomationOptions.MaxActiveRefreshIntervalMinutes)
        {
            return $"localAutomation.activeRefreshIntervalMinutes must be between {LocalAutomationOptions.MinActiveRefreshIntervalMinutes} and {LocalAutomationOptions.MaxActiveRefreshIntervalMinutes}";
        }

        if (options.CooldownMinutes is < LocalAutomationOptions.MinCooldownMinutes or > LocalAutomationOptions.MaxCooldownMinutes)
        {
            return $"localAutomation.cooldownMinutes must be between {LocalAutomationOptions.MinCooldownMinutes} and {LocalAutomationOptions.MaxCooldownMinutes}";
        }

        return null;
    }

    private static string? ValidateUiPreferences(UiPreferencesOptions? options)
    {
        if (options is null)
        {
            return null;
        }

        if (!UiPreferencesOptions.AllowedPresets.Contains(options.Preset, StringComparer.OrdinalIgnoreCase))
        {
            return "ui.preset must be one of: " + string.Join(", ", UiPreferencesOptions.AllowedPresets);
        }

        if (!UiPreferencesOptions.AllowedModes.Contains(options.Mode, StringComparer.OrdinalIgnoreCase))
        {
            return "ui.mode must be one of: " + string.Join(", ", UiPreferencesOptions.AllowedModes);
        }

        if (options.AccentHue is < UiPreferencesOptions.MinAccentHue or > UiPreferencesOptions.MaxAccentHue)
        {
            return $"ui.accentHue must be between {UiPreferencesOptions.MinAccentHue} and {UiPreferencesOptions.MaxAccentHue}";
        }

        if (!UiPreferencesOptions.AllowedShells.Contains(options.Shell, StringComparer.OrdinalIgnoreCase))
        {
            return "ui.shell must be one of: " + string.Join(", ", UiPreferencesOptions.AllowedShells);
        }

        if (!UiPreferencesOptions.AllowedDensities.Contains(options.Density, StringComparer.OrdinalIgnoreCase))
        {
            return "ui.density must be one of: " + string.Join(", ", UiPreferencesOptions.AllowedDensities);
        }

        if (!UiPreferencesOptions.AllowedTypographies.Contains(options.Typography, StringComparer.OrdinalIgnoreCase))
        {
            return "ui.typography must be one of: " + string.Join(", ", UiPreferencesOptions.AllowedTypographies);
        }

        if (options.RadiusLg is < UiPreferencesOptions.MinRadiusLg or > UiPreferencesOptions.MaxRadiusLg)
        {
            return $"ui.radiusLg must be between {UiPreferencesOptions.MinRadiusLg} and {UiPreferencesOptions.MaxRadiusLg}";
        }

        return null;
    }

    private static Result<Unit, string> Failure(string reason) => Result<Unit, string>.Failure(reason);
}
