using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

internal sealed class FollowerRoots : IDisposable
{
    public FollowerRoots()
    {
        Root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        LiveDirectory = Path.Combine(Root, "wsl", "live");
        AppData = Path.Combine(Root, "wsl", "appdata");
        StateFilePath = Path.Combine(Root, "wsl", ".claude.json");
        Store = Path.Combine(Root, "windows", "store");
        Mailbox = Path.Combine(Store, ".transit", "wsl");
        Directory.CreateDirectory(LiveDirectory);
        Directory.CreateDirectory(AppData);
        Directory.CreateDirectory(Mailbox);
    }

    public string Root { get; }

    public string LiveDirectory { get; }

    public string AppData { get; }

    public string StateFilePath { get; }

    public string Store { get; }

    public string Mailbox { get; }

    public TestClock Clock { get; } = new(new DateTimeOffset(2026, 9, 20, 9, 0, 0, TimeSpan.Zero));

    public CredentialMutationGate Gate { get; } = new();

    public string LivePath => Path.Combine(LiveDirectory, CredentialFiles.FileName);

    public string StagingPath => Path.Combine(LiveDirectory, StagedImportCredentialPairStore.StagingFileName);

    public string ClaimedPath(string email) => Path.Combine(Mailbox, email + ".credentials.json");

    public string ExportPath(string email) => Path.Combine(Mailbox, email + ".credentials.json.incoming");

    public string RefreshLockDirectory => Path.Combine(LiveDirectory, OAuthRefreshLock.DirectoryName);

    public SwitchOptions Options(string? failAfterStep = null) => new(
        LiveDirectory,
        StateFilePath,
        ProfilesRoot: Store,
        AppData,
        RefreshLockWaitBound: TimeSpan.FromSeconds(1),
        MutationGateTimeout: TimeSpan.FromSeconds(1),
        Mailbox,
        failAfterStep);

    public ImportJournal Journal() => new(AppData);

    public StagedImportCredentialPairStore Pairs() => new(LiveDirectory, Clock);

    public ClaudeStateFile StateFile() => new(StateFilePath);

    public ImportReconciler Reconciler(SwitchOptions? options = null) => new(
        options ?? Options(),
        Pairs(),
        Journal(),
        StateFile(),
        Clock,
        NullLogger<ImportReconciler>.Instance);

    public FollowerImport Follower(
        SwitchOptions? options = null,
        TimeSpan? commitBudget = null,
        TimeSpan? idleTimeout = null,
        TimeSpan? heartbeatInterval = null,
        CredentialMutationGate? gate = null,
        ClaudeStateFile? stateFile = null,
        ImportJournal? journal = null)
    {
        SwitchOptions resolved = options ?? Options();
        return new FollowerImport(
            resolved,
            new FollowerFiles(Pairs(), journal ?? Journal(), stateFile ?? StateFile()),
            Reconciler(resolved),
            gate ?? Gate,
            Clock,
            NullLogger<FollowerImport>.Instance)
        {
            CommitBudget = commitBudget ?? TimeSpan.FromSeconds(20),
            IdleTimeout = idleTimeout ?? TimeSpan.FromSeconds(120),
            HeartbeatInterval = heartbeatInterval ?? TimeSpan.FromMilliseconds(50),
        };
    }

    public string WriteConfig()
    {
        string path = Path.Combine(AppData, "config.json");
        JsonObject configuration = new()
        {
            ["role"] = "follower",
            ["liveConfigDirectory"] = LiveDirectory,
            ["stateFilePath"] = StateFilePath,
            ["appDataDirectory"] = AppData,
            ["profilesRoot"] = Store,
            ["mailbox"] = Mailbox,
            ["refreshLockWaitSeconds"] = 2,
            ["claudeExecutable"] = Path.Combine(Root, "unavailable-claude"),
        };
        File.WriteAllText(path, configuration.ToJsonString());
        return path;
    }

    public static JsonObject AccountJson(string email) => new() { ["accountUuid"] = "uuid-" + email, ["emailAddress"] = email };

    public async Task WriteStateFileAsync(string email, CancellationToken cancellationToken)
    {
        JsonObject state = new() { ["numStartups"] = 4, ["oauthAccount"] = AccountJson(email) };
        await File.WriteAllTextAsync(StateFilePath, state.ToJsonString(), cancellationToken);
    }

    public async Task<RefreshTokenFingerprint> WriteLiveAsync(string email, string refreshToken, CancellationToken cancellationToken)
    {
        await CredentialFiles.WriteAsync(LiveDirectory, refreshToken, cancellationToken);
        await WriteStateFileAsync(email, cancellationToken);
        return RefreshTokenFingerprint.FromRefreshToken(refreshToken);
    }

    public async Task<RefreshTokenFingerprint> WriteClaimedAsync(string email, string refreshToken, CancellationToken cancellationToken)
    {
        await File.WriteAllTextAsync(ClaimedPath(email), CredentialFiles.Shape(refreshToken).ToJsonString(), cancellationToken);
        return RefreshTokenFingerprint.FromRefreshToken(refreshToken);
    }

    public async Task<RefreshTokenFingerprint> WriteExportAsync(string email, string refreshToken, CancellationToken cancellationToken)
    {
        await File.WriteAllTextAsync(ExportPath(email), CredentialFiles.Shape(refreshToken).ToJsonString(), cancellationToken);
        return RefreshTokenFingerprint.FromRefreshToken(refreshToken);
    }

    public async Task<RefreshTokenFingerprint> WriteStagingAsync(string refreshToken, CancellationToken cancellationToken)
    {
        await File.WriteAllTextAsync(StagingPath, CredentialFiles.Shape(refreshToken).ToJsonString(), cancellationToken);
        return RefreshTokenFingerprint.FromRefreshToken(refreshToken);
    }

    public ImportRequest Request(string email, RefreshTokenFingerprint fingerprint, string outgoingEmail = "a@example.com") => new(
        new AccountEmail(email),
        ClaimedPath(email),
        fingerprint,
        AccountJson(email),
        ExportPath(outgoingEmail));

    public ImportRequest ReleaseRequest(string email, RefreshTokenFingerprint fingerprint) => new(
        new AccountEmail(email),
        null,
        fingerprint,
        null,
        ExportPath(email));

    public static async Task<RefreshTokenFingerprint?> FingerprintOfAsync(string path, CancellationToken cancellationToken)
    {
        CredentialPair? pair = await StagedImportCredentialPairStore.ReadFreshAsync(path, cancellationToken);
        return pair?.Fingerprint;
    }

    public static async Task<DateTimeOffset?> LoginExpiryOfAsync(string path, CancellationToken cancellationToken) =>
        (await StagedImportCredentialPairStore.ReadFreshAsync(path, cancellationToken))?.LoginExpiresAt;

    public async Task<IReadOnlyList<string>> NonStagingFilesHoldingAsync(RefreshTokenFingerprint fingerprint, CancellationToken cancellationToken)
    {
        List<string> found = [];
        foreach (string path in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
        {
            if (Path.GetFileName(path) == StagedImportCredentialPairStore.StagingFileName)
            {
                continue;
            }

            CredentialPair? pair;
            try
            {
                pair = await StagedImportCredentialPairStore.ReadFreshAsync(path, cancellationToken);
            }
            catch (IOException)
            {
                continue;
            }

            if (pair?.Fingerprint == fingerprint)
            {
                found.Add(path);
            }
        }

        return found;
    }

    [SuppressMessage("BannedApi", "RS0030:Do not use banned APIs", Justification = "Synchronous IDisposable.Dispose retries Windows delete-pending temp directory removal after child exit where Task.Delay cannot be awaited.")]
    public void Dispose()
    {
        Gate.Dispose();
        for (int attempt = 0; attempt < 10 && Directory.Exists(Root); attempt++)
        {
            try
            {
                Directory.Delete(Root, recursive: true);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
    }
}
