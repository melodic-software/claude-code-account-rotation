using System.Globalization;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Sandbox;

internal sealed record SandboxSideEffect(
    long Sequence,
    DateTimeOffset At,
    string Kind,
    string Target,
    IReadOnlyDictionary<string, string?> Details);

internal sealed record SandboxMutableSecret(
    string Organization,
    string Name,
    string Visibility,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<string> SelectedRepositories);

internal sealed record SandboxMutableOrgVariable(
    string Organization,
    string Name,
    string Value,
    string Visibility,
    IReadOnlyList<long> SelectedRepositoryIds);

internal sealed class SandboxRuntime
{
    private readonly Lock _gate = new();
    private readonly List<SandboxSideEffect> _sideEffects = [];
    private readonly Dictionary<string, SandboxAccountScenario> _accountsByEmail = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _tokenToEmail = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SandboxMutableSecret> _orgSecrets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SandboxMutableOrgVariable> _orgVariables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _repoVariables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _secrets = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _loggedOutDirectories = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly TimeProvider _clock;

    private SandboxScenario _scenario;
    private SandboxFaultState _faults;
    private long _nextSideEffectSequence;
    private int _refreshCounter;
    private bool _remoteControlRunning = true;

    public SandboxRuntime(
        SandboxOptions options,
        ClaudeCodeAccountRotationConfiguration configuration,
        SandboxScenario scenario,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(scenario);
        Options = options;
        Configuration = configuration;
        _clock = clock ?? TimeProvider.System;
        _scenario = scenario;
        _faults = scenario.Faults;
        LoadScenarioLocked(scenario, clearSideEffects: false);
    }

    public SandboxOptions Options { get; }

    public ClaudeCodeAccountRotationConfiguration Configuration { get; }

    public TimeProvider Clock => _clock;

    public string SecretsFilePath => Path.Combine(Configuration.AppDataDirectory, "sandbox-secrets.json");

    public SandboxScenario Scenario { get { lock (_gate) { return _scenario; } } }

    public SandboxFaultState Faults { get { lock (_gate) { return _faults; } } }

    public bool RemoteControlRunning
    {
        get { lock (_gate) { return _remoteControlRunning; } }
        set { lock (_gate) { _remoteControlRunning = value; } }
    }

    public void ReloadScenario(SandboxScenario scenario, bool clearSideEffects = true)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        lock (_gate)
        {
            LoadScenarioLocked(scenario, clearSideEffects);
        }
    }

    public void SetFaults(SandboxFaultState faults)
    {
        ArgumentNullException.ThrowIfNull(faults);
        lock (_gate)
        {
            _faults = faults;
        }
    }

    public void ClearSideEffects()
    {
        lock (_gate)
        {
            _sideEffects.Clear();
        }
    }

    public SandboxSideEffect RecordSideEffect(string kind, string target, IReadOnlyDictionary<string, string?>? details = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        lock (_gate)
        {
            SandboxSideEffect entry = new(
                ++_nextSideEffectSequence,
                _clock.GetUtcNow(),
                kind,
                target,
                details ?? new Dictionary<string, string?>(StringComparer.Ordinal));
            _sideEffects.Add(entry);
            return entry;
        }
    }

    public IReadOnlyList<SandboxSideEffect> GetSideEffects(string? kindFilter = null)
    {
        lock (_gate)
        {
            return string.IsNullOrWhiteSpace(kindFilter)
                ? [.. _sideEffects]
                : [.. _sideEffects.Where(e => string.Equals(e.Kind, kindFilter, StringComparison.OrdinalIgnoreCase))];
        }
    }

    public SandboxAccountScenario? FindAccountByEmail(string email)
    {
        lock (_gate)
        {
            return _accountsByEmail.GetValueOrDefault(email);
        }
    }

    public SandboxAccountScenario? FindAccountByToken(string token)
    {
        lock (_gate)
        {
            if (_tokenToEmail.TryGetValue(token, out string? email)
                && _accountsByEmail.TryGetValue(email, out SandboxAccountScenario? account))
            {
                return account;
            }

            return _accountsByEmail.Values.FirstOrDefault(candidate =>
                token.Contains(candidate.Email, StringComparison.OrdinalIgnoreCase));
        }
    }

    public void RegisterTokens(string email, string accessToken, string refreshToken)
    {
        lock (_gate)
        {
            _tokenToEmail[accessToken] = email;
            _tokenToEmail[refreshToken] = email;
        }
    }

    public int NextRefreshSequence()
    {
        lock (_gate)
        {
            return ++_refreshCounter;
        }
    }

    public bool UpdateAccountUsageWindow(string email, string windowKind, double percent, DateTimeOffset? resetsAt = null)
    {
        lock (_gate)
        {
            if (!_accountsByEmail.TryGetValue(email, out SandboxAccountScenario? existing))
            {
                return false;
            }

            string severity = SandboxUsagePayload.SeverityFor(percent);
            List<SandboxUsageWindowScenario> windows = [];
            bool updated = false;
            foreach (SandboxUsageWindowScenario window in existing.UsageWindows)
            {
                if (string.Equals(window.Kind, windowKind, StringComparison.OrdinalIgnoreCase))
                {
                    windows.Add(window with
                    {
                        Percent = percent,
                        Severity = severity,
                        ResetsAt = resetsAt ?? window.ResetsAt ?? _clock.GetUtcNow().AddHours(24),
                    });
                    updated = true;
                }
                else
                {
                    windows.Add(window);
                }
            }

            if (!updated)
            {
                windows.Add(new SandboxUsageWindowScenario(
                    windowKind,
                    percent,
                    resetsAt ?? _clock.GetUtcNow().AddHours(24),
                    severity));
            }

            SandboxAccountScenario next = existing with { UsageWindows = windows };
            _accountsByEmail[email] = next;
            _scenario = _scenario with
            {
                Accounts = [.. _scenario.Accounts.Select(a => string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase) ? next : a)],
            };
            return true;
        }
    }

    public IReadOnlyList<SandboxMutableSecret> ListOrgSecrets(string organization)
    {
        lock (_gate)
        {
            return
            [
                .. _orgSecrets.Values
                    .Where(s => string.Equals(s.Organization, organization, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(static s => s.Name, StringComparer.OrdinalIgnoreCase),
            ];
        }
    }

    public SandboxMutableSecret? FindOrgSecret(string organization, string name)
    {
        lock (_gate)
        {
            return _orgSecrets.GetValueOrDefault(ScopedKey(organization, name));
        }
    }

    public void UpsertOrgSecret(string organization, string name, string visibility, IReadOnlyList<string> repositories)
    {
        lock (_gate)
        {
            _orgSecrets[ScopedKey(organization, name)] = new SandboxMutableSecret(
                organization,
                name,
                visibility,
                _clock.GetUtcNow(),
                [.. repositories]);
        }
    }

    public SandboxMutableOrgVariable? FindOrgVariable(string organization, string name)
    {
        lock (_gate)
        {
            return _orgVariables.GetValueOrDefault(ScopedKey(organization, name));
        }
    }

    public bool TrySetOrgVariable(string organization, string name, string value, string? visibility = null, IReadOnlyList<long>? selectedRepositoryIds = null)
    {
        lock (_gate)
        {
            string key = ScopedKey(organization, name);
            if (!_orgVariables.TryGetValue(key, out SandboxMutableOrgVariable? existing))
            {
                return false;
            }

            _orgVariables[key] = existing with
            {
                Value = value,
                Visibility = visibility ?? existing.Visibility,
                SelectedRepositoryIds = selectedRepositoryIds ?? existing.SelectedRepositoryIds,
            };
            return true;
        }
    }

    public string? FindRepoVariable(string repository, string name)
    {
        lock (_gate)
        {
            return _repoVariables.GetValueOrDefault(ScopedKey(repository, name));
        }
    }

    public void MarkDirectoryLoggedOut(string configDirectory)
    {
        lock (_gate)
        {
            _loggedOutDirectories.Add(Path.GetFullPath(configDirectory));
        }
    }

    public void ClearDirectoryLoggedOut(string configDirectory)
    {
        lock (_gate)
        {
            _loggedOutDirectories.Remove(Path.GetFullPath(configDirectory));
        }
    }

    public bool IsDirectoryLoggedOut(string configDirectory)
    {
        lock (_gate)
        {
            return _loggedOutDirectories.Contains(Path.GetFullPath(configDirectory));
        }
    }

    public void WriteSecret(string key, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrEmpty(value);
        lock (_gate)
        {
            _secrets[key] = value;
        }
    }

    public string? ReadSecret(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        lock (_gate)
        {
            return _secrets.GetValueOrDefault(key);
        }
    }

    public bool DeleteSecret(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        lock (_gate)
        {
            return _secrets.Remove(key);
        }
    }

    public static string InitialAccessToken(string email) => "sandbox-access-" + email;

    public static string InitialRefreshToken(string email) => "sandbox-refresh-" + email;

    private void LoadScenarioLocked(SandboxScenario scenario, bool clearSideEffects)
    {
        _scenario = scenario;
        _faults = scenario.Faults;
        _accountsByEmail.Clear();
        _tokenToEmail.Clear();
        _orgSecrets.Clear();
        _orgVariables.Clear();
        _repoVariables.Clear();
        _secrets.Clear();
        _loggedOutDirectories.Clear();
        if (clearSideEffects)
        {
            _sideEffects.Clear();
        }

        foreach (SandboxAccountScenario account in scenario.Accounts)
        {
            _accountsByEmail[account.Email] = account;
            _tokenToEmail[InitialAccessToken(account.Email)] = account.Email;
            _tokenToEmail[InitialRefreshToken(account.Email)] = account.Email;
            if (AccountEmail.Parse(account.Email) is { IsSuccess: true } parsed)
            {
                AccountEmail email = parsed.Value;
                if (account.HasConsoleApiKey)
                {
                    _secrets[SecretNames.Target(SecretKind.ConsoleApiKey, email)] =
                        "sk-ant-api03-sandbox-" + ProfileFolderName.FromEmail(email);
                }

                if (account.HasCiToken)
                {
                    _secrets[SecretNames.Target(SecretKind.CiToken, email)] =
                        "sk-ant-oat01-sandbox-" + ProfileFolderName.FromEmail(email) + "-0123456789abcdef";
                }
            }
        }

        foreach (SandboxOrgSecretScenario secret in scenario.OrgSecrets)
        {
            _orgSecrets[ScopedKey(secret.Organization, secret.Name)] = new SandboxMutableSecret(
                secret.Organization,
                secret.Name,
                secret.Visibility,
                secret.UpdatedAt,
                secret.SelectedRepositories ?? []);
        }

        foreach (SandboxKillSwitchScenario sw in scenario.OrgKillSwitches)
        {
            _orgVariables[ScopedKey(sw.Organization, sw.Name)] = new SandboxMutableOrgVariable(
                sw.Organization,
                sw.Name,
                sw.Value,
                sw.Visibility,
                []);
        }

        foreach (SandboxRepoOverrideScenario repoOverride in scenario.RepoOverrides)
        {
            _repoVariables[ScopedKey(repoOverride.Repository, repoOverride.Name)] = repoOverride.Value;
        }
    }

    private static string ScopedKey(string scopeOwner, string name) => scopeOwner + "::" + name;
}

internal sealed class SandboxSecretStore(SandboxRuntime runtime) : ISecretStore
{
    public string DisplayName => "the in-memory sandbox secret store";

    public Task<Result<Unit, string>> ProbeAsync(CancellationToken cancellationToken) =>
        Task.FromResult(Result<Unit, string>.Success(Unit.Value));

    public Task<Result<Unit, string>> WriteAsync(SecretKind kind, AccountEmail email, string value, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        string key = SecretNames.Target(kind, email);
        runtime.WriteSecret(key, value);
        runtime.RecordSideEffect(
            "secret.write",
            key,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["kind"] = SecretNames.Kind(kind),
                ["email"] = email.Value,
                ["length"] = value.Length.ToString(CultureInfo.InvariantCulture),
            });
        return Task.FromResult(Result<Unit, string>.Success(Unit.Value));
    }

    public Task<Result<string?, string>> ReadAsync(SecretKind kind, AccountEmail email, CancellationToken cancellationToken)
    {
        string key = SecretNames.Target(kind, email);
        return Task.FromResult(Result<string?, string>.Success(runtime.ReadSecret(key)));
    }

    public Task<Result<Unit, string>> DeleteAsync(SecretKind kind, AccountEmail email, CancellationToken cancellationToken)
    {
        string key = SecretNames.Target(kind, email);
        _ = runtime.DeleteSecret(key);
        runtime.RecordSideEffect(
            "secret.delete",
            key,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["kind"] = SecretNames.Kind(kind),
                ["email"] = email.Value,
            });
        return Task.FromResult(Result<Unit, string>.Success(Unit.Value));
    }
}

internal sealed class SandboxBrowserLauncher(SandboxRuntime runtime) : IBrowserLauncher
{
    public Result<Unit, string> Launch(BrowserFamily browser, string? profileDirectory, Uri signInUrl)
    {
        ArgumentNullException.ThrowIfNull(signInUrl);
        runtime.RecordSideEffect(
            "browser.launch",
            browser.ToString().ToLowerInvariant(),
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["browser"] = browser.ToString().ToLowerInvariant(),
                ["profileDirectory"] = profileDirectory,
                ["urlHost"] = signInUrl.Host,
                ["urlPath"] = signInUrl.AbsolutePath,
            });
        return Result<Unit, string>.Success(Unit.Value);
    }
}

internal sealed class SandboxBrowserProfileReader(SandboxRuntime runtime) : IBrowserProfileReader
{
    public Task<IReadOnlyList<BrowserProfile>> ReadAsync(CancellationToken cancellationToken)
    {
        List<BrowserProfile> profiles = [];
        foreach (SandboxBrowserProfileScenario entry in runtime.Scenario.BrowserProfiles)
        {
            if (!Enum.TryParse(entry.Browser, ignoreCase: true, out BrowserFamily family))
            {
                continue;
            }

            AccountEmail? signedIn = entry.SignedInAs is not null
                && AccountEmail.Parse(entry.SignedInAs) is { IsSuccess: true } parsed
                    ? parsed.Value
                    : null;
            profiles.Add(new BrowserProfile(family, entry.Directory, entry.Name, signedIn));
        }

        return Task.FromResult<IReadOnlyList<BrowserProfile>>(profiles);
    }
}

internal sealed class SandboxRemoteControlTask(SandboxRuntime runtime) : IRemoteControlTask
{
    public string? Name => "sandbox-remote-control";

    public Task<Result<bool, string>> IsRunningAsync(CancellationToken cancellationToken) =>
        Task.FromResult(Result<bool, string>.Success(runtime.RemoteControlRunning));

    public Task<Result<Unit, string>> RestartAsync(bool startIfStopped, CancellationToken cancellationToken)
    {
        if (startIfStopped)
        {
            runtime.RemoteControlRunning = true;
        }

        runtime.RecordSideEffect(
            "remote-control.restart",
            Name!,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["startIfStopped"] = startIfStopped ? "true" : "false",
                ["running"] = runtime.RemoteControlRunning ? "true" : "false",
            });
        return Task.FromResult(Result<Unit, string>.Success(Unit.Value));
    }
}

internal sealed class SandboxDesktopNotifier(SandboxRuntime runtime) : IDesktopNotifier
{
    public Task<Result<Unit, string>> ShowAsync(string title, string body, CancellationToken cancellationToken)
    {
        runtime.RecordSideEffect(
            "desktop.notify",
            title,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["title"] = title,
                ["body"] = body,
            });
        return Task.FromResult(Result<Unit, string>.Success(Unit.Value));
    }
}

internal sealed class SandboxPeerTransport(SandboxRuntime runtime, IPeerCrypto crypto) : IPeerTransport
{
    public const string RefusalMessage = "sandbox mode blocks outbound peer transport egress";

    public IPeerCrypto Crypto { get; } = crypto ?? throw new ArgumentNullException(nameof(crypto));

    public PeerTransportKind Kind => PeerTransportKind.DirectMesh;

    public Task<Result<PeerTransportResponse, string>> SendAsync(
        PeerTransportRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        runtime.RecordSideEffect(
            "peer.send.blocked",
            request.Target.ToString(),
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["machine"] = request.Target.Machine.Value,
                ["side"] = request.Target.Side.Value,
                ["operation"] = request.Operation,
                ["payloadBytes"] = request.Payload.Length.ToString(CultureInfo.InvariantCulture),
            });
        return Task.FromResult(Result<PeerTransportResponse, string>.Failure(RefusalMessage));
    }

    public Task<Result<Unit, string>> ProbeAsync(
        TargetId target,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        runtime.RecordSideEffect(
            "peer.probe.blocked",
            target.ToString(),
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["machine"] = target.Machine.Value,
                ["side"] = target.Side.Value,
            });
        return Task.FromResult(Result<Unit, string>.Failure(RefusalMessage));
    }
}
