using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Platform;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

internal sealed class WslSwitchHarness : IDisposable
{
    public WslSwitchHarness()
    {
        Root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        LiveDirectory = Path.Combine(Root, "live");
        StateFilePath = Path.Combine(Root, ".claude.json");
        Store = Path.Combine(Root, "store");
        AppData = Path.Combine(Root, "appdata");
        Directory.CreateDirectory(LiveDirectory);
        Directory.CreateDirectory(Store);
        Directory.CreateDirectory(AppData);
        Mailbox = FileSystemCredentialPairStore.MailboxPath(Store, SideName.Wsl);
        Side = new FakePeerRotationInstance(Mailbox);
    }

    public string Root { get; }

    public string LiveDirectory { get; }

    public string StateFilePath { get; }

    public string Store { get; }

    public string AppData { get; }

    public string Mailbox { get; }

    public FakePeerRotationInstance Side { get; }

    public TestClock Clock { get; } = new(new DateTimeOffset(2026, 9, 20, 9, 0, 0, TimeSpan.Zero));

    public CredentialMutationGate Gate { get; } = new();

    public QuotaState Quota { get; } = new();

    public WslSwitchJournal Journal => new(AppData);

    public string JournalPath => Path.Combine(AppData, "state", "wsl-switch-journal.json");

    public string FolderFor(string email) => Path.Combine(Store, email);

    public string ClaimedPath(string email) => Path.Combine(Mailbox, FileSystemCredentialPairStore.ClaimedFileName(email));

    public string ExportPath(string email) => ClaimedPath(email) + FileSystemCredentialPairStore.IncomingSuffix;

    public string RecordPath(string email) => HolderRecordFile.PathIn(FolderFor(email));

    public string PairPath(string email) => Path.Combine(FolderFor(email), FileSystemCredentialPairStore.FileName);

    public SwitchOptions Options => new(
        LiveDirectory,
        StateFilePath,
        Store,
        AppData,
        RefreshLockWaitBound: TimeSpan.FromMilliseconds(200),
        MutationGateTimeout: TimeSpan.FromSeconds(1));

    public WslSwitch Coordinator(bool withPeer = true, MachineId? localMachine = null)
    {
        SwitchOptions options = Options;
        var pairs = new FileSystemCredentialPairStore(LiveDirectory, Store, Clock);
        ProfileFolderStore profiles = new(Store, NullLogger<ProfileFolderStore>.Instance);
#pragma warning disable CA2000 // PeerRegistry owns and disposes the Peer instances it holds.
        PeerRegistry peers = new(withPeer ? [new Peer(Side, null, Store)] : []);
#pragma warning restore CA2000
        ManagedLoginPolicyReader policy = new(Path.Combine(Root, "managed-settings.json"), static () => null, static () => null);
        return new WslSwitch(
            new WslHandOffServices(peers, pairs, new WslSwitchJournals(new WslSwitchJournal(AppData), new SwitchJournal(AppData))),
            new AccountFiles(
                pairs,
                profiles,
                new ClaudeStateFile(StateFilePath),
                new SharedStoreSlots(Store, enabled: true, Gate, new NoLoginsRunning(), NullLogger<SharedStoreSlots>.Instance) { LocalMachine = localMachine },
                new RecoveryFiles(options.AppDataDirectory, new ParkedCredentials(pairs, profiles), Quota, NullLogger<RecoveryFiles>.Instance, Clock)),
            new SwitchGuards(Gate, new NoLoginsRunning(), policy, Quota, options, Clock),
            NullLogger<WslSwitch>.Instance);
    }

    public static AccountEmail Email(string value) => AccountEmail.Parse(value).Value;

    public static JsonObject AccountJson(string email) => new() { ["accountUuid"] = "uuid-" + email, ["emailAddress"] = email };

    public async Task WriteLeaderLiveAsync(string email, string refreshToken, CancellationToken cancellationToken)
    {
        await CredentialFiles.WriteAsync(LiveDirectory, refreshToken, cancellationToken);
        JsonObject state = new() { ["numStartups"] = 5, ["oauthAccount"] = AccountJson(email) };
        await File.WriteAllTextAsync(StateFilePath, state.ToJsonString(), cancellationToken);
    }

    public async Task<RefreshTokenFingerprint> ParkedSlotAsync(string email, string refreshToken, CancellationToken cancellationToken)
    {
        await IdentifiedSlotAsync(email, cancellationToken);
        await CredentialFiles.WriteAsync(FolderFor(email), refreshToken, cancellationToken);
        return CredentialFiles.Pair(refreshToken).Fingerprint;
    }

    public async Task IdentifiedSlotAsync(string email, CancellationToken cancellationToken)
    {
        string folder = FolderFor(email);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, ProfileFolderStore.ProfileFileName), AccountJson(email).ToJsonString(), cancellationToken);
    }

    public async Task HeldSlotAsync(string email, SideName side, string refreshToken, CancellationToken cancellationToken)
    {
        await IdentifiedSlotAsync(email, cancellationToken);
        await HolderRecordFile.WriteAsync(
            FolderFor(email),
            new HolderRecord(side, CredentialFiles.Pair(refreshToken).Fingerprint, Clock.GetUtcNow()),
            cancellationToken);
    }

    public async Task<string> ProfileEmailAsync(string email, CancellationToken cancellationToken)
    {
        JsonNode profile = JsonNode.Parse(await File.ReadAllTextAsync(
            Path.Combine(FolderFor(email), ProfileFolderStore.ProfileFileName),
            cancellationToken))!;
        return profile["emailAddress"]!.GetValue<string>();
    }

    public async Task ClaimBySideAsync(string email, string refreshToken, CancellationToken cancellationToken)
    {
        await HeldSlotAsync(email, SideName.Wsl, refreshToken, cancellationToken);
        Directory.CreateDirectory(Mailbox);
        await File.WriteAllTextAsync(ClaimedPath(email), CredentialFiles.Shape(refreshToken).ToJsonString(), cancellationToken);
    }

    public async Task WriteExportAsync(string email, string refreshToken, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Mailbox);
        await File.WriteAllTextAsync(ExportPath(email), CredentialFiles.Shape(refreshToken).ToJsonString(), cancellationToken);
    }

    public IReadOnlyList<string> MailboxFiles() =>
        Directory.Exists(Mailbox) ? Directory.GetFiles(Mailbox) : [];

    public void Dispose()
    {
        Gate.Dispose();
        if (Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }
    }
}

internal sealed class FakePeerRotationInstance(string mailbox) : IPeerRotationInstance
{
    public SideName Side => SideName.Wsl;

    public List<string> Calls { get; } = [];

    public string? OutgoingEmail { get; set; } = "a@example.com";

    public string? OutgoingRefreshToken { get; set; } = "refresh-a";

    public string Version { get; set; } = AppComposition.Version;

    public int? ProtocolVersion { get; set; } = Core.Fleet.ProtocolVersion.Current.Value;

    public string? DashboardError { get; set; }

    public StatuslineSnapshot? Tee { get; set; }

    public DateTimeOffset? LoginExpiresAt { get; set; }

    public bool LiveLoginDead { get; set; }

    public Func<ImportRequest, Task<Result<ImportAnswer, string>>>? OnImport { get; set; }

    public void AnswerImport(string exportedToken, string namedToken, string outgoingEmail) =>
        OnImport = async request =>
        {
            await File.WriteAllTextAsync(
                request.ExportPath,
                CredentialFiles.Shape(exportedToken).ToJsonString(),
                TestContext.Current.CancellationToken);
            return Result<ImportAnswer, string>.Success(new ImportAnswer(
                CredentialFiles.Pair(namedToken).Fingerprint,
                WslSwitchHarness.Email(outgoingEmail),
                false,
                null));
        };

    public Func<Task<Result<LogOutAnswer, string>>>? OnLogOut { get; set; }

    public Func<Task<Result<ImportResult, string>>>? OnCommit { get; set; }

    public Func<Task<Result<Unit, string>>>? OnAbort { get; set; }

    public ImportStatus Status { get; set; } = new(false, null, null, null, "not imported: no record of it here");

    public string? StatusError { get; set; }

    public RefreshTokenFingerprint? OutgoingFingerprint =>
        OutgoingRefreshToken is string token ? CredentialFiles.Pair(token).Fingerprint : null;

    public Task<Result<PeerDashboard, string>> ReadDashboardAsync(CancellationToken cancellationToken)
    {
        Calls.Add("Dashboard");
        if (DashboardError is string error)
        {
            return Task.FromResult(Result<PeerDashboard, string>.Failure(error));
        }

        AccountEmail? email = OutgoingEmail is null ? null : WslSwitchHarness.Email(OutgoingEmail);
        JsonObject? account = OutgoingEmail is null ? null : WslSwitchHarness.AccountJson(OutgoingEmail);
        return Task.FromResult(Result<PeerDashboard, string>.Success(new PeerDashboard(
            SideName.Wsl,
            email,
            OutgoingFingerprint,
            null,
            Version,
            account,
            Tee,
            LoginExpiresAt,
            LiveLoginDead)
        {
            ProtocolVersion = ProtocolVersion,
        }));
    }

    private string? _lastClaimedPath;
    private string? _lastExportPath;

    public async Task<Result<ImportAnswer, string>> ImportAsync(ImportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        Calls.Add("Import");
        _lastClaimedPath = request.ClaimedPath;
        _lastExportPath = request.ExportPath;
        if (OnImport is not null)
        {
            return await OnImport(request);
        }

        if (OutgoingRefreshToken is not string token)
        {
            return Result<ImportAnswer, string>.Success(new ImportAnswer(null, null, false, null));
        }

        await File.WriteAllTextAsync(request.ExportPath, CredentialFiles.Shape(token).ToJsonString(), cancellationToken);
        return Result<ImportAnswer, string>.Success(new ImportAnswer(
            CredentialFiles.Pair(token).Fingerprint,
            OutgoingEmail is null ? null : WslSwitchHarness.Email(OutgoingEmail),
            false,
            null));
    }

    public async Task<Result<ImportResult, string>> CommitImportAsync(AccountEmail email, CancellationToken cancellationToken)
    {
        Calls.Add("Commit");
        if (OnCommit is not null)
        {
            return await OnCommit();
        }

        StagedImportCredentialPairStore.DeleteIfPresent(_lastClaimedPath ?? Path.Combine(mailbox, FileSystemCredentialPairStore.ClaimedFileName(email.Value)));
        return Result<ImportResult, string>.Success(Result());
    }

    public async Task<Result<Unit, string>> AbortImportAsync(AccountEmail email, CancellationToken cancellationToken)
    {
        Calls.Add("Abort");
        if (OnAbort is not null)
        {
            return await OnAbort();
        }

        if (_lastExportPath is string lastExport)
        {
            StagedImportCredentialPairStore.DeleteIfPresent(lastExport);
        }
        else if (OutgoingEmail is string outgoing)
        {
            StagedImportCredentialPairStore.DeleteIfPresent(
                Path.Combine(mailbox, FileSystemCredentialPairStore.ClaimedFileName(outgoing) + FileSystemCredentialPairStore.IncomingSuffix));
        }

        return Result<Unit, string>.Success(Unit.Value);
    }

    public Task<Result<ImportStatus, string>> ImportStatusAsync(AccountEmail email, CancellationToken cancellationToken)
    {
        Calls.Add("Status");
        return Task.FromResult(StatusError is string error
            ? Result<ImportStatus, string>.Failure(error)
            : Result<ImportStatus, string>.Success(Status));
    }

    public Func<Result<string, string>>? OnShutdown { get; set; }

    public Task<Result<string, string>> ShutdownAsync(CancellationToken cancellationToken)
    {
        Calls.Add("Shutdown");
        return OnShutdown is { } answer
            ? Task.FromResult(answer())
            : throw new NotSupportedException();
    }

    public async Task<Result<LogOutAnswer, string>> LogOutAsync(AccountEmail email, CancellationToken cancellationToken)
    {
        Calls.Add("LogOut");
        return OnLogOut is null
            ? Result<LogOutAnswer, string>.Success(new LogOutAnswer(true, email.Value + " is logged out of this side"))
            : await OnLogOut();
    }

    public List<(AccountEmail Email, RefreshTokenFingerprint? Expected)> UsageReads { get; } = [];

    public Queue<Result<PeerUsageRead, string>> UsageAnswers { get; } = new();

    public Task<Result<PeerUsageRead, string>> ReadUsageAsync(AccountEmail email, RefreshTokenFingerprint? expected, CancellationToken cancellationToken)
    {
        Calls.Add("ReadUsage");
        UsageReads.Add((email, expected));
        return Task.FromResult(UsageAnswers.Count > 0
            ? UsageAnswers.Dequeue()
            : Result<PeerUsageRead, string>.Failure("no usage answer scripted"));
    }

    public ImportResult Result() => new(
        OutgoingEmail is null || LiveLoginDead ? null : WslSwitchHarness.Email(OutgoingEmail),
        OutgoingFingerprint,
        OutgoingEmail is null || LiveLoginDead ? null : WslSwitchHarness.AccountJson(OutgoingEmail),
        false);
}

internal sealed class NoLoginsRunning : ILoginSessionRunner
{
    public Task<Result<LoginSession, string>> StartAsync(AccountEmail email, string folderPath, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<Result<LoginSession, string>> SubmitCodeAsync(LoginSessionId id, string code, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public LoginSession? Cancel(LoginSessionId id) => null;

    public LoginSession? Status(LoginSessionId id) => null;

    public bool IsRunningAgainst(string folderPath) => false;
}
