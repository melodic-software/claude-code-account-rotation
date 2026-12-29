using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Routing;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Sandbox;

internal static class SandboxComposition
{
    public const string MarkerFileName = ".ccar-sandbox";

    public static void ApplySandboxServices(IServiceCollection services, SandboxRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(runtime);

        ObservabilityOptions obs = runtime.Configuration.EffectiveObservability;
        services.Replace(ServiceDescriptor.Singleton(runtime));
        services.Replace(ServiceDescriptor.Singleton(provider => new RollingJsonLogProvider(
            runtime.Configuration.AppDataDirectory,
            obs,
            provider.GetService<TimeProvider>() ?? TimeProvider.System,
            filePrefix: "leader",
            environment: static _ => null)));
        services.Replace(ServiceDescriptor.Singleton(provider => new AppEventBus(
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<AppEventBus>>(),
            webhookUrlResolver: static () => null,
            hashWebhookEmailsResolver: () => obs.HashAccountEmailsInMetrics)));
        services.Replace(ServiceDescriptor.Singleton(provider =>
        {
            OtlpJsonExporter exporter = new(
                obs,
                provider.GetRequiredService<ILogger<OtlpJsonExporter>>(),
                environment: static _ => null);
            provider.GetRequiredService<RollingJsonLogProvider>().AttachOtlpExporter(exporter);
            provider.GetService<UiTelemetryStore>()?.AttachOtlpExporter(exporter);
            return exporter;
        }));
        services.Replace(ServiceDescriptor.Singleton<ISecretStore, SandboxSecretStore>());
        services.Replace(ServiceDescriptor.Singleton<ICiSecretWriter, SandboxCiSecretWriter>());
        services.Replace(ServiceDescriptor.Singleton<IGhVariableWriter, SandboxGhVariableWriter>());
        services.Replace(ServiceDescriptor.Singleton<IGhApiReader, SandboxGhApiReader>());
        services.Replace(ServiceDescriptor.Singleton<IGhActionsRerunClient, SandboxGhActionsRerunClient>());

        services.Replace(ServiceDescriptor.Singleton<SandboxClaudeCli, SandboxClaudeCli>());
        services.Replace(ServiceDescriptor.Singleton<IClaudeCliAuthStatus>(static provider => provider.GetRequiredService<SandboxClaudeCli>()));
        services.Replace(ServiceDescriptor.Singleton<IClaudeCliLogout>(static provider => provider.GetRequiredService<SandboxClaudeCli>()));

        services.Replace(ServiceDescriptor.Singleton<ILiveUsageReader, SandboxLiveUsageReader>());
        services.Replace(ServiceDescriptor.Singleton<IUsageEndpointClient, SandboxUsageEndpointClient>());
        services.Replace(ServiceDescriptor.Singleton<ITokenRefreshClient, SandboxTokenRefreshClient>());
        services.Replace(ServiceDescriptor.Singleton<IAdminApiKeysClient, SandboxAdminApiKeysClient>());

        services.Replace(ServiceDescriptor.Singleton<IBrowserLauncher, SandboxBrowserLauncher>());
        services.Replace(ServiceDescriptor.Singleton<IBrowserProfileReader, SandboxBrowserProfileReader>());
        services.Replace(ServiceDescriptor.Singleton<IRemoteControlTask, SandboxRemoteControlTask>());
        services.Replace(ServiceDescriptor.Singleton<IDesktopNotifier, SandboxDesktopNotifier>());
        services.Replace(ServiceDescriptor.Singleton<IPeerTransport, SandboxPeerTransport>());

        services.Replace(ServiceDescriptor.Singleton<SandboxLoginSessionRunner, SandboxLoginSessionRunner>());
        services.Replace(ServiceDescriptor.Singleton<ILoginSessionRunner>(static provider => provider.GetRequiredService<SandboxLoginSessionRunner>()));
        services.Replace(ServiceDescriptor.Singleton<ISessionFamilyLoginRunner>(static provider => provider.GetRequiredService<SandboxLoginSessionRunner>()));
        services.Replace(ServiceDescriptor.Singleton<ICiTokenSessionRunner, SandboxCiTokenSessionRunner>());

        services.AddHostedService<SandboxBootstrapper>();
    }

    public static Result<Unit, string> ValidateSandboxRootForSeeding(string sandboxRoot, string? realConfigPath = null)
    {
        Result<string, string> guarded = SandboxPathGuard.Validate(sandboxRoot, realConfigPath);
        if (guarded.IsFailure)
        {
            return Result<Unit, string>.Failure(guarded.Error);
        }

        string root = guarded.Value;
        bool seedable = !Directory.Exists(root)
            || File.Exists(Path.Combine(root, MarkerFileName))
            || !Directory.EnumerateFileSystemEntries(root).Any();
        if (seedable)
        {
            return Result<Unit, string>.Success(Unit.Value);
        }

        return Result<Unit, string>.Failure(
            $"refusing to seed or modify non-empty directory '{root}' because it lacks the '{MarkerFileName}' marker");
    }

    public static void WriteSandboxMarker(string sandboxRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sandboxRoot);
        Directory.CreateDirectory(sandboxRoot);
        string markerPath = Path.Combine(sandboxRoot, MarkerFileName);
        if (!File.Exists(markerPath))
        {
            File.WriteAllText(markerPath, "claude-code-account-rotation sandbox\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
    }

    internal static string ResolveSandboxRoot(ClaudeCodeAccountRotationConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        string fullAppData = Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.AppDataDirectory));
        return Path.GetDirectoryName(fullAppData)
            ?? throw new InvalidOperationException("Cannot determine sandbox root directory from appDataDirectory: " + config.AppDataDirectory);
    }

    public static Task SeedSandboxFilesAsync(
        ClaudeCodeAccountRotationConfiguration config,
        SandboxScenario scenario,
        CancellationToken cancellationToken = default) =>
        SeedSandboxFilesAsync(config, scenario, realConfigPath: null, cancellationToken);

    public static async Task SeedSandboxFilesAsync(
        ClaudeCodeAccountRotationConfiguration config,
        SandboxScenario scenario,
        string? realConfigPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(scenario);

        string sandboxRoot = ResolveSandboxRoot(config);
        Result<Unit, string> rootCheck = ValidateSandboxRootForSeeding(sandboxRoot, realConfigPath);
        if (rootCheck.IsFailure)
        {
            throw new InvalidOperationException("Refusing to seed sandbox root: " + rootCheck.Error);
        }

        EnsureGuardedPath(config.AppDataDirectory, "appDataDirectory", realConfigPath);
        EnsureGuardedPath(config.LiveConfigDirectory, "liveConfigDirectory", realConfigPath);
        EnsureGuardedPath(config.ProfilesRoot, "profilesRoot", realConfigPath);

        WriteSandboxMarker(sandboxRoot);
        Directory.CreateDirectory(config.AppDataDirectory);
        Directory.CreateDirectory(Path.Combine(config.AppDataDirectory, "state"));
        RecreateDirectory(config.LiveConfigDirectory);
        RecreateDirectory(config.ProfilesRoot);
        if (File.Exists(config.StateFilePath))
        {
            File.Delete(config.StateFilePath);
        }

        string legacySecretsFile = Path.Combine(config.AppDataDirectory, "sandbox-secrets.json");
        if (File.Exists(legacySecretsFile))
        {
            File.Delete(legacySecretsFile);
        }

        var today = DateOnly.FromDateTime(scenario.GeneratedAt.UtcDateTime);
        JsonArray rosterAccounts = [];
        JsonObject usageCache = [];

        foreach (SandboxAccountScenario account in scenario.Accounts)
        {
            Result<AccountEmail, string> parsedEmail = AccountEmail.Parse(account.Email);
            if (parsedEmail.IsFailure)
            {
                continue;
            }

            AccountEmail email = parsedEmail.Value;
            string folder = Path.Combine(config.ProfilesRoot, ProfileFolderName.FromEmail(email));
            Directory.CreateDirectory(folder);

            JsonObject accountBlock = BuildOAuthAccountBlock(email.Value, scenario.GeneratedAt);
            await AtomicJsonFile.WriteAsync(Path.Combine(folder, ProfileFolderStore.ProfileFileName), accountBlock, cancellationToken);

            if (account.HasCredentials)
            {
                await SeedCredentialsAsync(account.IsLive ? config.LiveConfigDirectory : folder, email, scenario.GeneratedAt, cancellationToken);
                if (account.IsLive)
                {
                    await SeedLiveStateAsync(config.StateFilePath, accountBlock, cancellationToken);
                }
            }

            await SeedSecondaryHoldersAsync(folder, email, account.SecondaryHolders ?? [], scenario.GeneratedAt, cancellationToken);
            rosterAccounts.Add(BuildRosterAccountJson(account, email, today));
            usageCache[email.Value] = BuildUsageCacheEntryJson(BuildUsageSnapshot(email, account, scenario.GeneratedAt));
        }

        await AtomicJsonFile.WriteAsync(
            Path.Combine(config.AppDataDirectory, RosterFile.FileName),
            new JsonObject { ["accounts"] = rosterAccounts },
            cancellationToken);

        await AtomicJsonFile.WriteAsync(
            Path.Combine(config.AppDataDirectory, "state", UsageSnapshotCache.FileName),
            usageCache,
            cancellationToken);

        await SeedLaneHistoryAsync(config.AppDataDirectory, scenario.LaneHistory, cancellationToken);
    }

    private static async Task SeedCredentialsAsync(
        string folder,
        AccountEmail email,
        DateTimeOffset generatedAt,
        CancellationToken cancellationToken) =>
        await AtomicJsonFile.WriteAsync(
            Path.Combine(folder, FileSystemCredentialPairStore.FileName),
            BuildCredentialJson(
                SandboxRuntime.InitialAccessToken(email.Value),
                SandboxRuntime.InitialRefreshToken(email.Value),
                generatedAt),
            cancellationToken);

    private static async Task SeedLiveStateAsync(string stateFilePath, JsonObject accountBlock, CancellationToken cancellationToken)
    {
        JsonObject stateJson = new()
        {
            ["numStartups"] = 3,
            ["hasCompletedOnboarding"] = true,
            ["oauthAccount"] = accountBlock.DeepClone(),
        };
        await AtomicJsonFile.WriteAsync(stateFilePath, stateJson, cancellationToken);
    }

    private static async Task SeedSecondaryHoldersAsync(
        string accountFolder,
        AccountEmail email,
        IReadOnlyList<string> sides,
        DateTimeOffset generatedAt,
        CancellationToken cancellationToken)
    {
        foreach ((int index, string side) in sides.Index().Where(static holder => !string.IsNullOrWhiteSpace(holder.Item)))
        {
            SessionFamilyId familyId = SessionFamilyId.Parse("s" + (index + 2).ToString(CultureInfo.InvariantCulture)).Value;
            string slotPath = SessionFamilyStore.SlotPathFor(accountFolder, familyId);
            Directory.CreateDirectory(slotPath);
            var fingerprint = RefreshTokenFingerprint.FromRefreshToken(SandboxRuntime.InitialRefreshToken(email.Value) + "-" + side);
            await HolderRecordFile.WriteAsync(
                slotPath,
                new HolderRecord(new SideName(side), fingerprint, generatedAt),
                cancellationToken);
        }
    }

    public static Task HydrateLiveStateAsync(
        IServiceProvider services,
        SandboxRuntime runtime,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(runtime);

        return HydrateLiveStateAsync(
            new LiveStateStores(
                services.GetService<QuotaState>(),
                services.GetService<RosterFile>(),
                services.GetService<LaneCatalogStore>(),
                services.GetService<UsageSnapshotCache>()),
            runtime,
            cancellationToken);
    }

    private sealed record LiveStateStores(QuotaState? Quota, RosterFile? RosterFile, LaneCatalogStore? LaneCatalog, UsageSnapshotCache? Cache);

    private static async Task HydrateLiveStateAsync(
        LiveStateStores stores,
        SandboxRuntime runtime,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        (QuotaState? quota, RosterFile? rosterFile, LaneCatalogStore? laneCatalog, UsageSnapshotCache? cache) = stores;

        DateTimeOffset now = runtime.Clock.GetUtcNow();
        if (quota is not null)
        {
            foreach (SandboxAccountScenario account in runtime.Scenario.Accounts)
            {
                if (AccountEmail.Parse(account.Email) is not { IsSuccess: true } parsed)
                {
                    continue;
                }

                UsageSnapshot snapshot = BuildUsageSnapshot(parsed.Value, account, now);
                quota.RecordSnapshot(snapshot);
                if (cache is not null)
                {
                    await cache.SaveAsync(parsed.Value, snapshot);
                }
            }

            if (rosterFile is not null)
            {
                Roster roster = await rosterFile.ReadAsync(cancellationToken);
                IReadOnlyList<UsageAlert> alerts = UsageAlerts.Evaluate(new RosterUsage(roster, quota.MergedLimitsFor, now));
                quota.RecordAlerts(alerts, now);
            }
        }

        if (laneCatalog is not null && laneCatalog.Source is not null)
        {
            _ = await laneCatalog.RefreshAsync(cancellationToken);
        }
    }

    internal static UsageSnapshot BuildUsageSnapshot(AccountEmail email, SandboxAccountScenario account, DateTimeOffset capturedAt)
    {
        List<UsageLimit> limits = [];
        foreach (SandboxUsageWindowScenario window in account.UsageWindows)
        {
            LimitKind kind = UsageResponseParser.KindOf(window.Kind);
            string group = kind == LimitKind.Session ? "session" : "weekly";
            limits.Add(new UsageLimit(
                window.Kind,
                kind,
                group,
                window.Percent,
                window.Severity ?? SandboxUsagePayload.SeverityFor(window.Percent),
                window.ResetsAt,
                window.ScopeDisplayName,
                window.IsActive,
                capturedAt));
        }

        return new UsageSnapshot(
            email,
            capturedAt,
            QuotaSource.Cached,
            limits,
            new ExtraUsageState(false, "not_enabled", false));
    }

    private static void EnsureGuardedPath(string path, string label, string? realConfigPath = null)
    {
        Result<string, string> check = SandboxPathGuard.Validate(path, realConfigPath);
        if (check.IsFailure)
        {
            throw new InvalidOperationException("Refusing to seed sandbox " + label + ": " + check.Error);
        }
    }

    private static void RecreateDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }

        Directory.CreateDirectory(path);
    }

    private static JsonObject BuildOAuthAccountBlock(string email, DateTimeOffset fetchedAt) => new()
    {
        ["accountUuid"] = "sandbox-uuid-" + email,
        ["emailAddress"] = email,
        ["profileFetchedAt"] = fetchedAt.ToUnixTimeMilliseconds(),
    };

    private static JsonObject BuildCredentialJson(string accessToken, string refreshToken, DateTimeOffset now) => new()
    {
        ["claudeAiOauth"] = new JsonObject
        {
            ["accessToken"] = accessToken,
            ["refreshToken"] = refreshToken,
            ["expiresAt"] = now.AddHours(8).ToUnixTimeMilliseconds(),
            ["refreshTokenExpiresAt"] = now.AddDays(28).ToUnixTimeMilliseconds(),
            ["scopes"] = new JsonArray("user:inference", "user:profile"),
            ["subscriptionType"] = "max",
        },
    };

    private static JsonObject BuildRosterAccountJson(SandboxAccountScenario account, AccountEmail email, DateOnly today)
    {
        JsonArray roles = [];
        foreach (SandboxCiRoleScenario role in account.CiRoles)
        {
            CiRole ciRole = new(role.Prefix, CiSecretScope.Organization, role.Organization, role.TokenSecretOverride);
            JsonObject roleJson = CiRoleJson.Write(ciRole);
            roleJson["tokenSetOn"] = (role.TokenSetOn ?? today).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            roleJson["tokenSetAt"] = role.TokenSetAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
            roleJson["keySetOn"] = role.Keyed ? (role.KeySetOn ?? today).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
            roleJson["keySetAt"] = role.Keyed ? role.KeySetAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) : null;
            roles.Add(roleJson);
        }

        string todayText = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return new JsonObject
        {
            ["email"] = email.Value,
            ["alias"] = account.Alias,
            ["browser"] = account.Browser,
            ["browserProfileDirectory"] = account.BrowserProfileDirectory,
            ["paused"] = account.Paused,
            ["notes"] = null,
            ["ciTokenGeneratedOn"] = account.CiRoles.Count > 0 ? todayText : null,
            ["ciTokenSecret"] = null,
            ["consoleApiKeySetOn"] = account.HasConsoleApiKey ? todayText : null,
            ["adminKeySetOn"] = null,
            ["ciTokenStoredOn"] = account.HasCiToken ? todayText : null,
            ["costSettingsConfirmedOn"] = account.CostSettingsConfirmed ? todayText : null,
            ["apiCreditResetDay"] = account.ApiCreditResetDay,
            ["apiCreditExhaustedAt"] = null,
            ["ciRoles"] = roles,
        };
    }

    private static JsonObject BuildUsageCacheEntryJson(UsageSnapshot snapshot)
    {
        JsonObject entry = PeerSyncJson.UsageSnapshotToJson(snapshot);
        _ = entry.Remove("account");
        return entry;
    }

    private static async Task SeedLaneHistoryAsync(
        string appDataDirectory,
        IReadOnlyList<SandboxLaneHistoryScenario> history,
        CancellationToken cancellationToken)
    {
        string historyPath = Path.Combine(appDataDirectory, LaneHistoryFile.FileName);
        string previousPath = Path.Combine(appDataDirectory, LaneHistoryFile.PreviousFileName);
        if (File.Exists(previousPath))
        {
            File.Delete(previousPath);
        }

        StringBuilder lines = new();
        foreach (SandboxLaneHistoryScenario entry in history.OrderBy(static h => h.At))
        {
            CiRole role = new(entry.Prefix, CiSecretScope.Organization, entry.Organization);
            LaneHistoryEntry record = new(entry.At, role, entry.Half, entry.Account, entry.Previous, entry.Via);
            lines.Append(record.ToJson().ToJsonString()).Append('\n');
        }

        await File.WriteAllTextAsync(historyPath, lines.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);
    }

    private sealed class SandboxBootstrapper(
        SandboxRuntime runtime,
        QuotaState quota,
        RosterFile rosterFile,
        LaneCatalogStore laneCatalog,
        UsageSnapshotCache cache) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) =>
            HydrateLiveStateAsync(new LiveStateStores(quota, rosterFile, laneCatalog, cache), runtime, cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
