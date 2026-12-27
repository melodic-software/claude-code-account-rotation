using System.Text;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

public sealed class PeerV2ChildRelayCleanupTests : IDisposable
{
    private const string Incoming = "b@example.com";
    private static readonly MachineId _caller = MachineId.Parse("desktop-01").Value;
    private static readonly MachineId _local = MachineId.Parse("laptop-01").Value;

    private static readonly DateTimeOffset _start = new(2026, 12, 20, 4, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
    private readonly CredentialMutationGate _gate = new();
    private readonly PeerKeyMaterial _callerKeys = PeerKeyMaterial.Generate();
    private readonly PeerKeyMaterial _localKeys = PeerKeyMaterial.Generate();
    private readonly string _profiles;
    private readonly string _mailbox;
    private readonly FakePeerRotationInstance _child;

    public PeerV2ChildRelayCleanupTests()
    {
        _profiles = Path.Combine(_root, "profiles");
        _mailbox = FileSystemCredentialPairStore.MailboxPath(_profiles, SideName.Wsl);
        _child = new FakePeerRotationInstance(_mailbox);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnUnreachableChildLeavesNoRelayFileAndReleasesTheGate()
    {
        _child.DashboardError = "child is off";

        Result<PeerV2Protocol.PeerV2ImportAnswerView, string> answer = await ImportAsync();

        answer.Error.ShouldBe("child is off");
        _child.Calls.ShouldBe(["Dashboard"]);
        await ShouldBeUnwoundAsync();
    }

    [Fact]
    public async Task AChildThatRefusesTheImportLeavesNoRelayFileAndReleasesTheGate()
    {
        _child.OnImport = async request =>
        {
            await File.WriteAllTextAsync(request.ExportPath, "partial", Token);
            return Result<ImportAnswer, string>.Failure("child refused");
        };

        Result<PeerV2Protocol.PeerV2ImportAnswerView, string> answer = await ImportAsync();

        answer.Error.ShouldBe("child refused");
        _child.Calls.ShouldBe(["Dashboard", "Import"]);
        await ShouldBeUnwoundAsync();
    }

    [Fact]
    public async Task AnExportThatDoesNotVerifyIsAbortedBeforeTheRelayFilesAreDeleted()
    {
        int filesAtAbort = 0;
        _child.OnImport = async request =>
        {
            await File.WriteAllTextAsync(request.ExportPath, CredentialFiles.Shape("refresh-other").ToJsonString(), Token);
            return Result<ImportAnswer, string>.Success(new ImportAnswer(CredentialFiles.Pair("refresh-a").Fingerprint, null, false, null));
        };
        _child.OnAbort = () =>
        {
            filesAtAbort = Directory.GetFiles(_mailbox).Length;
            return Task.FromResult(Result<Unit, string>.Success(Unit.Value));
        };

        Result<PeerV2Protocol.PeerV2ImportAnswerView, string> answer = await ImportAsync();

        answer.Error.ShouldBe("child side export failed native fingerprint verification");
        _child.Calls.ShouldBe(["Dashboard", "Import", "Abort"]);
        filesAtAbort.ShouldBe(2);
        await ShouldBeUnwoundAsync();
    }

    [Fact]
    public async Task AnImportThatThrowsLeavesNoRelayFileAndReleasesTheGate()
    {
        _child.OnImport = async request =>
        {
            await File.WriteAllTextAsync(request.ExportPath, "partial", Token);
            throw new IOException("mailbox went away");
        };

        await Should.ThrowAsync<IOException>(() => ImportAsync());

        await ShouldBeUnwoundAsync();
    }

    [Fact]
    public async Task DisposingTheHandlerDeletesTheRelayFilesAndAbortsTheChildImport()
    {
        _child.OnAbort = static () => Task.FromResult(Result<Unit, string>.Success(Unit.Value));

        Result<PeerV2Protocol.PeerV2ImportAnswerView, string> answer = await ImportAsync();

        answer.IsSuccess.ShouldBeTrue(answer.IsFailure ? answer.Error : null);
        _child.Calls.ShouldBe(["Dashboard", "Import", "Abort"]);
        await ShouldBeUnwoundAsync();
    }

    [Fact]
    public async Task ATimedOutImportReleasesTheGateAndAbortsTheChildWhenItsFilesCannotBeDeleted()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes make the directory read-only.");

        PeerDrainTests.TimerDrivenClock clock = new(_start);
        _child.OnAbort = static () => Task.FromResult(Result<Unit, string>.Success(Unit.Value));

        await ImportAsync(clock, () =>
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            UnixFileMode mode = File.GetUnixFileMode(_mailbox);
            File.SetUnixFileMode(_mailbox, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                clock.Advance(TimeSpan.FromHours(1));
            }
            finally
            {
                File.SetUnixFileMode(_mailbox, mode);
            }
        });

        _child.Calls.ShouldBe(["Dashboard", "Import", "Abort"]);
        using IDisposable permit = await _gate.AcquireAsync(TimeSpan.Zero, Token);
    }

    public void Dispose()
    {
        _gate.Dispose();
        _callerKeys.Dispose();
        _localKeys.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private async Task ShouldBeUnwoundAsync()
    {
        Directory.GetFiles(_mailbox).ShouldBeEmpty();
        using IDisposable permit = await _gate.AcquireAsync(TimeSpan.Zero, Token);
    }

    private async Task<Result<PeerV2Protocol.PeerV2ImportAnswerView, string>> ImportAsync(TimeProvider? clock = null, Action? whileActive = null)
    {
        string live = Path.Combine(_root, "live");
        string appData = Path.Combine(_root, "appdata");
        string statePath = Path.Combine(_root, ".claude.json");
        Directory.CreateDirectory(live);
        Directory.CreateDirectory(appData);
        SwitchOptions options = new(live, statePath, _profiles, appData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
        ClaudeCodeAccountRotationConfiguration configuration = ConfigurationDefaults.ForUser(_root, appData, live);
        EcdsaEcdhPeerCrypto callerCrypto = new(_callerKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_local] = _localKeys.PublicBundle });
        EcdsaEcdhPeerCrypto localCrypto = new(_localKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_caller] = _callerKeys.PublicBundle });
        using PeerRegistry children = new([new Peer(_child, null, _profiles)]);
        await using PeerV2ImportHandler handler = new(
            localCrypto,
            new PeerV2ImportStorage(options, new ClaudeStateFile(statePath), _gate, children),
            configuration,
            clock ?? new TestClock(_start));

        RefreshTokenFingerprint fingerprint = CredentialFiles.Pair("refresh-b").Fingerprint;
        byte[] aad = PeerV2Protocol.ImportAad(Incoming, SideName.Wsl.Value, fingerprint.Sha256Hex);
        byte[] plaintext = Encoding.UTF8.GetBytes(CredentialFiles.Shape("refresh-b").ToJsonString());
        PeerV2Protocol.PeerV2ImportRequestBody body = new()
        {
            Email = Incoming,
            TargetSide = SideName.Wsl.Value,
            Fingerprint = fingerprint.Sha256Hex,
            Account = AppFactory.AccountJson(Incoming),
            SealedCredentials = PeerV2Protocol.ToWire(callerCrypto.Seal(plaintext, _local, aad).Value),
        };
        Result<PeerV2Protocol.PeerV2ImportAnswerView, string> answer = await handler.ImportAsync(_caller, body, Token);
        whileActive?.Invoke();
        return answer;
    }
}
