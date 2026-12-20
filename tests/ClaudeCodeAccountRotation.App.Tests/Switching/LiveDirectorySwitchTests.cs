using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

public sealed class LiveDirectorySwitchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
    private readonly string _liveDirectory;
    private readonly string _stateFilePath;
    private readonly string _profilesRoot;
    private readonly string _appData;
    private readonly CannedAuthStatus _cli = new();
    private readonly RecordingLogger<LiveDirectorySwitch> _log = new();
    private readonly CredentialMutationGate _gate = new();
    private readonly QuotaState _quota = new();

    public LiveDirectorySwitchTests()
    {
        _liveDirectory = Path.Combine(_root, "live");
        _stateFilePath = Path.Combine(_root, ".claude.json");
        _profilesRoot = Path.Combine(_root, "profiles");
        _appData = Path.Combine(_root, "appdata");
        Directory.CreateDirectory(_liveDirectory);
        Directory.CreateDirectory(_profilesRoot);
    }

    private static AccountEmail Email(string value) => AccountEmail.Parse(value).Value;

    private static JsonObject AccountJson(string email) => new() { ["accountUuid"] = "uuid-" + email, ["emailAddress"] = email };

    /// <summary>A temporary file name in the shape <c>AtomicBytesFile</c> forms it.</summary>
    private static string TemporaryName(string intendedFileName) =>
        "." + intendedFileName + "." + Guid.NewGuid().ToString("N") + ".tmp";

    private async Task WriteStateFileAsync(string email, int startups = 7)
    {
        JsonObject state = new() { ["numStartups"] = startups, ["oauthAccount"] = AccountJson(email), ["trailing"] = "kept" };
        await File.WriteAllTextAsync(_stateFilePath, state.ToJsonString(), TestContext.Current.CancellationToken);
    }

    private async Task<string> ParkedProfileAsync(string email, string refreshToken)
    {
        string folder = Path.Combine(_profilesRoot, email);
        await CredentialFiles.WriteAsync(folder, refreshToken, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(folder, "profile.json"), AccountJson(email).ToJsonString(), TestContext.Current.CancellationToken);
        return folder;
    }

    public static bool OnUnix => !OperatingSystem.IsWindows();

    private LiveDirectorySwitch Switch(
        TimeSpan? lockWait = null,
        TimeSpan? gateTimeout = null,
        ICredentialPairStore? pairs = null,
        ILoginSessionRunner? logins = null,
        bool sharedStore = false,
        Func<string, long?>? deviceId = null,
        Func<string, string, int>? rename = null)
    {
        SwitchOptions options = new(_liveDirectory, _stateFilePath, _profilesRoot, _appData, lockWait ?? TimeSpan.FromSeconds(2), gateTimeout ?? TimeSpan.FromMilliseconds(200));
        ICredentialPairStore store = pairs ?? new FileSystemCredentialPairStore(_liveDirectory, _profilesRoot, TimeProvider.System);
        ProfileFolderStore folders = new(_profilesRoot, NullLogger<ProfileFolderStore>.Instance);
        return new LiveDirectorySwitch(
            store,
            new ClaudeStateFile(_stateFilePath),
            folders,
            new SwitchJournal(_appData),
            _gate,
            logins ?? new NoLoginRunning(),
            _cli,
            new ManagedLoginPolicyReader(Path.Combine(_root, "managed-settings.json"), static () => null, static () => null),
            new RecoveryFiles(options, store, folders, _quota, NullLogger<RecoveryFiles>.Instance),
            _quota,
            new SharedStoreSlots(_profilesRoot, sharedStore, _gate, logins ?? new NoLoginRunning(), NullLogger<SharedStoreSlots>.Instance),
            options,
            TimeProvider.System,
            _log,
            deviceId,
            rename);
    }

    private async Task<string?> StateFileEmailAsync()
    {
        var node = JsonNode.Parse(await File.ReadAllTextAsync(_stateFilePath, TestContext.Current.CancellationToken));
        return node?["oauthAccount"]?["emailAddress"]?.GetValue<string>();
    }

    [Theory]
    [InlineData(true, "b@example.com", null)]
    [InlineData(false, null, "reports no login")]
    [InlineData(true, null, "names no account")]
    public async Task ASwitchLogsAWarningOnlyWhenTheCliReportsNoLoginOrNoAccountAfterIt(bool loggedIn, string? email, string? warning)
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        _cli.LoggedIn = loggedIn;
        _cli.AccountAddress = email;

        Result<SwitchOutcome, SwitchRefusal> result = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        result.IsSuccess.ShouldBeTrue();
        string[] expected = warning is null ? [] : ["claude auth status " + warning + " after the switch to b@example.com"];
        _log.Warnings.ShouldBe(expected);
    }

    [Fact]
    public async Task ASwitchToALoginTheTokenEndpointRejectedIsRefusedAsExpired()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        _cli.AccountAddress = "b@example.com";
        _quota.RecordLoginDead(Email("b@example.com"), CredentialFiles.Pair("refresh-b").Fingerprint);

        Result<SwitchOutcome, SwitchRefusal> refused = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        refused.Error.ShouldBe(SwitchRefusal.TargetLoginExpired);
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken))
            .ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        (await CredentialFiles.FingerprintAsync(Path.Combine(_profilesRoot, "b@example.com"), TestContext.Current.CancellationToken))
            .ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);

        _quota.RecordLoginDead(Email("b@example.com"), CredentialFiles.Pair("refresh-b-older").Fingerprint);

        Result<SwitchOutcome, SwitchRefusal> allowed = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        allowed.IsSuccess.ShouldBeTrue(allowed.IsFailure ? allowed.Error.ToString() : "");
    }

    [Fact]
    public async Task SwitchParksTheLivePairUnparksTheTargetAndPatchesTheStateFile()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        _cli.AccountAddress = "b@example.com";

        Result<SwitchOutcome, SwitchRefusal> result = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.ToString() : "");
        result.Value.Now.ShouldBe(Email("b@example.com"));
        result.Value.ParkedAs.ShouldBe(Email("a@example.com"));
        result.Value.IdentityMismatchWarning.ShouldBeFalse();
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
        (await CredentialFiles.FingerprintAsync(Path.Combine(_profilesRoot, "a@example.com"), TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        File.Exists(Path.Combine(_profilesRoot, "a@example.com", "profile.json")).ShouldBeTrue();
        (await StateFileEmailAsync()).ShouldBe("b@example.com");
        JsonNode patchedState = JsonNode.Parse(await File.ReadAllTextAsync(_stateFilePath, TestContext.Current.CancellationToken))!;
        patchedState["trailing"]!.GetValue<string>().ShouldBe("kept");
        patchedState["hasCompletedOnboarding"].ShouldBeNull();
        File.Exists(Path.Combine(_appData, "state", "switch-journal.json")).ShouldBeFalse();
        Directory.Exists(Path.Combine(_liveDirectory, OAuthRefreshLock.DirectoryName)).ShouldBeFalse();
    }

    [Fact]
    public async Task SwitchIsRefusedWhileARefreshPassIsInFlight()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        _cli.AccountAddress = "b@example.com";
        _quota.TryBeginRun().ShouldBeTrue();

        Result<SwitchOutcome, SwitchRefusal> refused = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        refused.IsFailure.ShouldBeTrue();
        refused.Error.ShouldBe(SwitchRefusal.RefreshInProgress);
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);

        _quota.EndRun();

        Result<SwitchOutcome, SwitchRefusal> allowed = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        allowed.IsSuccess.ShouldBeTrue(allowed.IsFailure ? allowed.Error.ToString() : "");
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
    }

    [Fact]
    public async Task SwitchWithoutALivePairOnlyUnparks()
    {
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        _cli.AccountAddress = "b@example.com";

        Result<SwitchOutcome, SwitchRefusal> result = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        result.Value.ParkedAs.ShouldBeNull();
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
    }

    [Fact]
    public async Task ACliReportThatDisagreesIsSurfacedAsAWarning()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        _cli.AccountAddress = "c@example.com";

        Result<SwitchOutcome, SwitchRefusal> result = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        result.Value.IdentityMismatchWarning.ShouldBeTrue();
    }

    [Fact]
    public async Task SwitchRefusesWhileAFreshRefreshLockIsHeldAndMovesNothing()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        Directory.CreateDirectory(Path.Combine(_liveDirectory, OAuthRefreshLock.DirectoryName));

        Result<SwitchOutcome, SwitchRefusal> result = await Switch(lockWait: TimeSpan.FromMilliseconds(300)).SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        result.Error.ShouldBe(SwitchRefusal.RefreshLockPresent);
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        (await StateFileEmailAsync()).ShouldBe("a@example.com");
    }

    [Fact]
    public async Task SwitchRefusesAnUnknownTarget()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");

        Result<SwitchOutcome, SwitchRefusal> result = await Switch().SwitchToAsync(Email("nobody@example.com"), TestContext.Current.CancellationToken);

        result.Error.ShouldBe(SwitchRefusal.TargetHasNoCredentials);
    }

    [Fact]
    public async Task SwitchRefusesToUnparkAFolderALoginIsRunningAgainst()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        string folder = await ParkedProfileAsync("b@example.com", "refresh-b");

        Result<SwitchOutcome, SwitchRefusal> result =
            await Switch(logins: new NoLoginRunning(folder)).SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        result.Error.ShouldBe(SwitchRefusal.LoginInProgress);
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        (await CredentialFiles.FingerprintAsync(folder, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
    }

    [Fact]
    public async Task SwitchSetsAsideAnOlderFamilyInTheOutgoingSlotAndParksTheLivePair()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a-new", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        string outgoingFolder = await ParkedProfileAsync("a@example.com", "refresh-a-old");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        _cli.AccountAddress = "b@example.com";

        Result<SwitchOutcome, SwitchRefusal> result = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.ToString() : "");
        result.Value.ParkedAs.ShouldBe(Email("a@example.com"));
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
        (await CredentialFiles.FingerprintAsync(outgoingFolder, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a-new").Fingerprint);
        RefreshTokenFingerprint older = CredentialFiles.Pair("refresh-a-old").Fingerprint;
        string setAside = Path.Combine(_appData, "quarantine", "superseded", "a@example.com-" + older.Sha256Hex[..12]);
        (await CredentialFiles.FingerprintAsync(setAside, TestContext.Current.CancellationToken)).ShouldBe(older);
        File.Exists(Path.Combine(_appData, "state", "switch-journal.json")).ShouldBeFalse();

        _cli.AccountAddress = "a@example.com";
        Result<SwitchOutcome, SwitchRefusal> back = await Switch().SwitchToAsync(Email("a@example.com"), TestContext.Current.CancellationToken);

        back.IsSuccess.ShouldBeTrue(back.IsFailure ? back.Error.ToString() : "");
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a-new").Fingerprint);
    }

    [Fact]
    public async Task SwitchRefusesAnOutgoingSlotHoldingTheLivePairsOwnLineageAndJournalsNothing()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        string outgoingFolder = await ParkedProfileAsync("a@example.com", "refresh-a");
        string incomingFolder = await ParkedProfileAsync("b@example.com", "refresh-b");

        Result<SwitchOutcome, SwitchRefusal> result = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SwitchRefusal.OutgoingSlotHoldsPair);
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        (await CredentialFiles.FingerprintAsync(outgoingFolder, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        (await CredentialFiles.FingerprintAsync(incomingFolder, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
        Directory.Exists(Path.Combine(_appData, "quarantine")).ShouldBeFalse();
        File.Exists(Path.Combine(_appData, "state", "switch-journal.json")).ShouldBeFalse();
    }

    [Fact]
    public async Task SwitchRefusesATargetWhoseFolderIsTheOutgoingSlotAndMovesNothing()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        string folder = Path.Combine(_profilesRoot, "a@example.com");
        await CredentialFiles.WriteAsync(folder, "refresh-b", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(folder, "profile.json"), AccountJson("b@example.com").ToJsonString(), TestContext.Current.CancellationToken);

        Result<SwitchOutcome, SwitchRefusal> result = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SwitchRefusal.OutgoingSlotHoldsPair);
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        (await CredentialFiles.FingerprintAsync(folder, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
        Directory.Exists(Path.Combine(_appData, "quarantine")).ShouldBeFalse();
        File.Exists(Path.Combine(_appData, "state", "switch-journal.json")).ShouldBeFalse();
    }

    [Fact(SkipUnless = nameof(OnWindows), Skip = "An exclusive open blocks other readers only on Windows")]
    public async Task SwitchRefusesAnOutgoingSlotFileItCannotOpenAndJournalsNothing()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        string outgoingFolder = await ParkedProfileAsync("a@example.com", "refresh-a-old");
        await ParkedProfileAsync("b@example.com", "refresh-b");

        Result<SwitchOutcome, SwitchRefusal> result;
        using (new FileStream(Path.Combine(outgoingFolder, FileSystemCredentialPairStore.FileName), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);
        }

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SwitchRefusal.OutgoingSlotHoldsPair);
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        (await CredentialFiles.FingerprintAsync(outgoingFolder, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a-old").Fingerprint);
        File.Exists(Path.Combine(_appData, "state", "switch-journal.json")).ShouldBeFalse();
    }

    public static bool OnWindows => OperatingSystem.IsWindows();

    [Fact]
    public async Task SwitchRefusesAnOutgoingSlotHoldingAFileThatIsNotAPairAndJournalsNothing()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        string outgoingFolder = await ParkedProfileAsync("a@example.com", "refresh-a-old");
        string slotFile = Path.Combine(outgoingFolder, FileSystemCredentialPairStore.FileName);
        await File.WriteAllTextAsync(slotFile, "{\"claudeAiOauth\":{\"refre", TestContext.Current.CancellationToken);
        await ParkedProfileAsync("b@example.com", "refresh-b");

        Result<SwitchOutcome, SwitchRefusal> result = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SwitchRefusal.OutgoingSlotHoldsPair);
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        File.Exists(slotFile).ShouldBeTrue();
        Directory.Exists(Path.Combine(_appData, "quarantine")).ShouldBeFalse();
        File.Exists(Path.Combine(_appData, "state", "switch-journal.json")).ShouldBeFalse();
    }

    [Fact]
    public async Task SwitchRefusesToParkIntoAFolderALoginIsRunningAgainst()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        string outgoingFolder = Path.Combine(_profilesRoot, "a@example.com");

        Result<SwitchOutcome, SwitchRefusal> result =
            await Switch(logins: new NoLoginRunning(outgoingFolder)).SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        result.Error.ShouldBe(SwitchRefusal.LoginInProgress);
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
    }

    [Fact]
    public async Task ATornParkedCredentialFileIsLeftInPlaceAndTheScanContinues()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        string torn = await ParkedProfileAsync("b@example.com", "refresh-b");
        string tornFile = Path.Combine(torn, CredentialFiles.FileName);
        await File.WriteAllTextAsync(tornFile, "{", TestContext.Current.CancellationToken);
        string duplicate = await ParkedProfileAsync("c@example.com", "refresh-a");

        ReconciliationReport report = await Switch().ReconcileAsync(TestContext.Current.CancellationToken);

        (await File.ReadAllTextAsync(tornFile, TestContext.Current.CancellationToken)).ShouldBe("{");
        report.Quarantined.ShouldHaveSingleItem().ShouldContain("c@example.com");
        File.Exists(Path.Combine(duplicate, CredentialFiles.FileName)).ShouldBeFalse();
    }

    [Fact]
    public async Task ATornLiveCredentialFileDoesNotFailReconciliation()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(_liveDirectory, CredentialFiles.FileName), "{", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        string parked = await ParkedProfileAsync("b@example.com", "refresh-b");

        ReconciliationReport report = await Switch().ReconcileAsync(TestContext.Current.CancellationToken);

        report.SwitchingBlocked.ShouldBeFalse();
        report.Quarantined.ShouldBeEmpty();
        (await File.ReadAllTextAsync(Path.Combine(_liveDirectory, CredentialFiles.FileName), TestContext.Current.CancellationToken)).ShouldBe("{");
        File.Exists(Path.Combine(parked, CredentialFiles.FileName)).ShouldBeTrue();
    }

    [Fact]
    public async Task StartupQuarantinesADuplicateLineageAndBlocksSwitchingUntilCleared()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        string duplicateFolder = await ParkedProfileAsync("c@example.com", "refresh-a");

        ReconciliationReport report = await Switch().ReconcileAsync(TestContext.Current.CancellationToken);

        report.Quarantined.ShouldHaveSingleItem().ShouldContain("c@example.com");
        File.Exists(Path.Combine(duplicateFolder, CredentialFiles.FileName)).ShouldBeFalse();
        Directory.GetFiles(Path.Combine(_appData, "quarantine"), "*", SearchOption.AllDirectories).ShouldHaveSingleItem();
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);

        Result<SwitchOutcome, SwitchRefusal> blocked = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);
        blocked.Error.ShouldBe(SwitchRefusal.LiveIdentityUnverified);

        Directory.Delete(Path.Combine(_appData, "quarantine"), recursive: true);
        _cli.AccountAddress = "b@example.com";
        (await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task ASupersededFamilyInQuarantineIsKeptAndBlocksNoSwitch()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        string quarantined = Path.Combine(_appData, "quarantine", "superseded", "20260920T090000Z-c@example.com");
        await CredentialFiles.WriteAsync(quarantined, "refresh-c-on-wsl", TestContext.Current.CancellationToken);
        _cli.AccountAddress = "b@example.com";

        ReconciliationReport report = await Switch().ReconcileAsync(TestContext.Current.CancellationToken);
        Result<SwitchOutcome, SwitchRefusal> allowed = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        report.SwitchingBlocked.ShouldBeFalse();
        allowed.IsSuccess.ShouldBeTrue(allowed.IsFailure ? allowed.Error.ToString() : string.Empty);
        (await CredentialFiles.FingerprintAsync(quarantined, TestContext.Current.CancellationToken))
            .ShouldBe(CredentialFiles.Pair("refresh-c-on-wsl").Fingerprint);
    }

    [Fact]
    public async Task StartupQuarantinesACredentialPairLeftInATemporaryFile()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        string folder = await ParkedProfileAsync("b@example.com", "refresh-b");
        string stranded = Path.Combine(folder, TemporaryName(CredentialFiles.FileName));
        await File.WriteAllTextAsync(stranded, CredentialFiles.Shape("refresh-rotated").ToJsonString(), TestContext.Current.CancellationToken);

        ReconciliationReport report = await Switch().ReconcileAsync(TestContext.Current.CancellationToken);

        File.Exists(stranded).ShouldBeFalse();
        string quarantined = report.Quarantined.ShouldHaveSingleItem();
        quarantined.ShouldContain("-temp-b@example.com");
        (await CredentialFiles.FingerprintAsync(Path.GetDirectoryName(quarantined)!, TestContext.Current.CancellationToken)).ShouldBeNull();
        JsonNode.Parse(await File.ReadAllTextAsync(quarantined, TestContext.Current.CancellationToken))!["claudeAiOauth"]!["refreshToken"]!
            .GetValue<string>().ShouldBe("refresh-rotated");
        report.SwitchingBlocked.ShouldBeTrue();
    }

    [Fact(SkipUnless = nameof(OnUnix), Skip = "Device ids are the Unix volume check; Windows compares drive roots")]
    public async Task ACredentialTemporaryOnTheSameInjectedDeviceMovesToQuarantine()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        string folder = await ParkedProfileAsync("b@example.com", "refresh-b");
        string stranded = Path.Combine(folder, TemporaryName(CredentialFiles.FileName));
        await File.WriteAllTextAsync(stranded, CredentialFiles.Shape("refresh-rotated").ToJsonString(), TestContext.Current.CancellationToken);

        ReconciliationReport report = await Switch(deviceId: static _ => 1L).ReconcileAsync(TestContext.Current.CancellationToken);

        File.Exists(stranded).ShouldBeFalse();
        report.Quarantined.ShouldHaveSingleItem();
        CopiesOf(_root, "refresh-rotated").ShouldBe(1);
    }

    [Fact(SkipUnless = nameof(OnUnix), Skip = "Device ids are the Unix volume check; Windows compares drive roots")]
    public async Task ACredentialTemporaryOnADifferentInjectedDeviceStaysPutAndIsNotCopied()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        string folder = await ParkedProfileAsync("b@example.com", "refresh-b");
        string stranded = Path.Combine(folder, TemporaryName(CredentialFiles.FileName));
        await File.WriteAllTextAsync(stranded, CredentialFiles.Shape("refresh-rotated").ToJsonString(), TestContext.Current.CancellationToken);
        Func<string, long?> deviceId = path =>
            Path.GetFullPath(path).StartsWith(_profilesRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? 1L : 2L;

        ReconciliationReport report = await Switch(deviceId: deviceId).ReconcileAsync(TestContext.Current.CancellationToken);

        File.Exists(stranded).ShouldBeTrue();
        report.Quarantined.ShouldBeEmpty();
        report.SwitchingBlocked.ShouldBeTrue();
        report.Banner.ShouldNotBeNull().ShouldContain(stranded);
        CopiesOf(_root, "refresh-rotated").ShouldBe(1);
    }

    [Fact(SkipUnless = nameof(OnUnix), Skip = "rename(2) EXDEV is the Unix refusal; Windows compares drive roots")]
    public async Task ACredentialTemporaryWhoseRenameReportsCrossDeviceStaysPutAndIsNotCopied()
    {
        // A bind mount has the same device id, and rename still returns EXDEV across mount points:
        // https://man7.org/linux/man-pages/man2/rename.2.html
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        string folder = await ParkedProfileAsync("b@example.com", "refresh-b");
        string stranded = Path.Combine(folder, TemporaryName(CredentialFiles.FileName));
        await File.WriteAllTextAsync(stranded, CredentialFiles.Shape("refresh-rotated").ToJsonString(), TestContext.Current.CancellationToken);

        ReconciliationReport report = await Switch(deviceId: static _ => 1L, rename: static (_, _) => SameVolume.CrossDeviceError)
            .ReconcileAsync(TestContext.Current.CancellationToken);

        File.Exists(stranded).ShouldBeTrue();
        report.Quarantined.ShouldBeEmpty();
        report.SwitchingBlocked.ShouldBeTrue();
        report.Banner.ShouldNotBeNull().ShouldContain(stranded);
        CopiesOf(_root, "refresh-rotated").ShouldBe(1);
    }

    private static int CopiesOf(string root, string refreshToken) =>
        Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Count(path => File.ReadAllText(path).Contains(refreshToken, StringComparison.Ordinal))
            : 0;

    [Fact]
    public async Task ASwitchRefusesWhileACredentialTemporaryIsStrandedInPlace()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        _cli.AccountAddress = "b@example.com";
        string stranded = Path.Combine(_liveDirectory, TemporaryName(CredentialFiles.FileName));
        await File.WriteAllTextAsync(stranded, CredentialFiles.Shape("refresh-rotated").ToJsonString(), TestContext.Current.CancellationToken);

        Result<SwitchOutcome, SwitchRefusal> blocked = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        blocked.Error.ShouldBe(SwitchRefusal.LiveIdentityUnverified);
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);

        File.Delete(stranded);
        (await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task ANonCredentialTemporaryDoesNotBlockASwitch()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        _cli.AccountAddress = "b@example.com";
        await File.WriteAllTextAsync(
            Path.Combine(_liveDirectory, TemporaryName(".claude.json")),
            """{"numStartups":3}""",
            TestContext.Current.CancellationToken);

        (await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task StartupQuarantinesACredentialTemporaryThatIsTruncated()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        string folder = await ParkedProfileAsync("b@example.com", "refresh-b");
        string truncated = Path.Combine(folder, TemporaryName(CredentialFiles.FileName));
        await File.WriteAllTextAsync(truncated, """{"claudeAiOauth":{"accessToken":"acc","refreshTok""", TestContext.Current.CancellationToken);

        ReconciliationReport report = await Switch().ReconcileAsync(TestContext.Current.CancellationToken);

        File.Exists(truncated).ShouldBeFalse();
        string quarantined = report.Quarantined.ShouldHaveSingleItem();
        (await File.ReadAllTextAsync(quarantined, TestContext.Current.CancellationToken)).ShouldContain("refreshTok");
        report.SwitchingBlocked.ShouldBeTrue();
    }

    [Fact]
    public async Task ADirectoryThatCannotBeListedCostsOnlyItself()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        string stranded = Path.Combine(_liveDirectory, TemporaryName(CredentialFiles.FileName));
        await File.WriteAllTextAsync(stranded, CredentialFiles.Shape("refresh-rotated").ToJsonString(), TestContext.Current.CancellationToken);
        string unlistable = Path.Combine(_profilesRoot, "b@example.com");
        Directory.CreateDirectory(unlistable);
        DenyListing(unlistable);
        try
        {
            Should.Throw<UnauthorizedAccessException>(() => Directory.EnumerateFiles(unlistable, "*").ToList());

            ReconciliationReport report = await Switch().ReconcileAsync(TestContext.Current.CancellationToken);

            report.JournalOutcome.ShouldBe("no open journal");
            File.Exists(stranded).ShouldBeFalse();
            report.Quarantined.ShouldHaveSingleItem().ShouldContain("-temp-live");
            report.SwitchingBlocked.ShouldBeTrue();
        }
        finally
        {
            AllowListing(unlistable);
        }
    }

    private static void DenyListing(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            DenyListingOnWindows(directory);
        }
        else
        {
            File.SetUnixFileMode(directory, UnixFileMode.None);
        }
    }

    private static void AllowListing(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            AllowListingOnWindows(directory);
        }
        else
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void DenyListingOnWindows(string directory)
    {
        DirectoryInfo info = new(directory);
        System.Security.AccessControl.DirectorySecurity security = info.GetAccessControl();
        security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
            System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.ListDirectory,
            System.Security.AccessControl.AccessControlType.Deny));
        info.SetAccessControl(security);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void AllowListingOnWindows(string directory)
    {
        DirectoryInfo info = new(directory);
        System.Security.AccessControl.DirectorySecurity security = info.GetAccessControl();
        security.RemoveAccessRuleAll(new System.Security.AccessControl.FileSystemAccessRule(
            System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.ListDirectory,
            System.Security.AccessControl.AccessControlType.Deny));
        info.SetAccessControl(security);
    }

    [Fact]
    public async Task StartupDeletesATemporaryFileThatHoldsNoCredentialPair()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        string residue = Path.Combine(_liveDirectory, TemporaryName(".claude.json"));
        await File.WriteAllTextAsync(residue, """{"numStartups":3}""", TestContext.Current.CancellationToken);
        string foreign = Path.Combine(_liveDirectory, "something.tmp");
        await File.WriteAllTextAsync(foreign, "not ours", TestContext.Current.CancellationToken);

        ReconciliationReport report = await Switch().ReconcileAsync(TestContext.Current.CancellationToken);

        File.Exists(residue).ShouldBeFalse();
        File.Exists(foreign).ShouldBeTrue();
        report.Quarantined.ShouldBeEmpty();
        report.SwitchingBlocked.ShouldBeFalse();
    }

    [Fact]
    public async Task TheSweepReachesTheLiveDirectoryTheProfilesAndAppData()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        string folder = await ParkedProfileAsync("b@example.com", "refresh-b");
        Directory.CreateDirectory(Path.Combine(_appData, "recovery"));
        string[] stranded =
        [
            Path.Combine(_liveDirectory, TemporaryName(CredentialFiles.FileName)),
            Path.Combine(folder, TemporaryName(CredentialFiles.FileName)),
            Path.Combine(_appData, "recovery", TemporaryName("b.credentials.json")),
        ];
        foreach ((string path, int index) in stranded.Select(static (path, index) => (path, index)))
        {
            await File.WriteAllTextAsync(path, CredentialFiles.Shape("rotated-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToJsonString(), TestContext.Current.CancellationToken);
        }

        ReconciliationReport report = await Switch().ReconcileAsync(TestContext.Current.CancellationToken);

        report.Quarantined.Count.ShouldBe(3);
        stranded.ShouldAllBe(path => !File.Exists(path));
    }

    [Fact]
    public async Task ACrashBetweenUnparkAndPatchIsReconciledAtStartup()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-b", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        string folderA = await ParkedProfileAsync("a@example.com", "refresh-a");
        string folderB = Path.Combine(_profilesRoot, "b@example.com");
        Directory.CreateDirectory(folderB);
        await File.WriteAllTextAsync(Path.Combine(folderB, "profile.json"), AccountJson("b@example.com").ToJsonString(), TestContext.Current.CancellationToken);
        SwitchJournal journal = new(_appData);
        await journal.WriteAsync(new SwitchJournalEntry(
            Email("a@example.com"), CredentialFiles.Pair("refresh-a").Fingerprint, folderA,
            Email("b@example.com"), CredentialFiles.Pair("refresh-b").Fingerprint, folderB,
            SwitchStep.Unparked, DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);

        Result<SwitchOutcome, SwitchRefusal> beforeReconcile = await Switch().SwitchToAsync(Email("a@example.com"), TestContext.Current.CancellationToken);
        beforeReconcile.Error.ShouldBe(SwitchRefusal.LiveIdentityUnverified);

        ReconciliationReport report = await Switch().ReconcileAsync(TestContext.Current.CancellationToken);

        report.JournalOutcome.ShouldContain("completed");
        (await StateFileEmailAsync()).ShouldBe("b@example.com");
        (await journal.ReadOpenAsync(TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task ACrashAfterParkingIsUnwoundAtStartup()
    {
        await WriteStateFileAsync("a@example.com");
        string folderA = await ParkedProfileAsync("a@example.com", "refresh-a");
        string folderB = await ParkedProfileAsync("b@example.com", "refresh-b");
        await new SwitchJournal(_appData).WriteAsync(new SwitchJournalEntry(
            Email("a@example.com"), CredentialFiles.Pair("refresh-a").Fingerprint, folderA,
            Email("b@example.com"), CredentialFiles.Pair("refresh-b").Fingerprint, folderB,
            SwitchStep.Parked, DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);

        ReconciliationReport report = await Switch().ReconcileAsync(TestContext.Current.CancellationToken);

        report.JournalOutcome.ShouldContain("unwound");
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        (await CredentialFiles.FingerprintAsync(folderB, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
        (await StateFileEmailAsync()).ShouldBe("a@example.com");
    }

    [Fact]
    public async Task AnUnwindWaitsForTheRefreshLockAndMovesNothingWhileASessionHoldsIt()
    {
        await WriteStateFileAsync("a@example.com");
        string folderA = await ParkedProfileAsync("a@example.com", "refresh-a");
        string folderB = await ParkedProfileAsync("b@example.com", "refresh-b");
        SwitchJournal journal = new(_appData);
        await journal.WriteAsync(new SwitchJournalEntry(
            Email("a@example.com"), CredentialFiles.Pair("refresh-a").Fingerprint, folderA,
            Email("b@example.com"), CredentialFiles.Pair("refresh-b").Fingerprint, folderB,
            SwitchStep.Parked, DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);
        Directory.CreateDirectory(Path.Combine(_liveDirectory, OAuthRefreshLock.DirectoryName));

        ReconciliationReport report = await Switch(lockWait: TimeSpan.FromMilliseconds(300)).ReconcileAsync(TestContext.Current.CancellationToken);

        report.SwitchingBlocked.ShouldBeTrue();
        report.JournalOutcome.ShouldContain("not unwound yet");
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken)).ShouldBeNull();
        (await CredentialFiles.FingerprintAsync(folderA, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        (await journal.ReadOpenAsync(TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }

    [Fact]
    [SuppressMessage("Usage", "VSTHRD003:Avoid awaiting foreign Tasks", Justification = "Test synchronization helper awaits a TaskCompletionSource inside AfterParkAsync to hold the first switch while testing concurrent serialization.")]
    public async Task ConcurrentSwitchesSerializeAndLeaveOneHolderPerLineage()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        await ParkedProfileAsync("c@example.com", "refresh-c");
        TaskCompletionSource<bool> holding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        DelegatingPairStore pairs = new(new FileSystemCredentialPairStore(_liveDirectory, _profilesRoot, TimeProvider.System))
        {
            AfterParkAsync = async () =>
            {
                holding.TrySetResult(true);
                await release.Task;
            },
        };
        LiveDirectorySwitch executor = Switch(gateTimeout: TimeSpan.Zero, pairs: pairs);
        _cli.AccountAddress = "b@example.com";
        Task<Result<SwitchOutcome, SwitchRefusal>> toB = executor.SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);
        try
        {
            Task arrived = await Task.WhenAny(holding.Task, toB);
            if (toB.IsFaulted)
            {
                await toB;
            }

            arrived.ShouldBeSameAs(holding.Task, "the first switch must reach the park while it still holds the gate");
            Task<Result<SwitchOutcome, SwitchRefusal>> toC = executor.SwitchToAsync(Email("c@example.com"), TestContext.Current.CancellationToken);
            Result<SwitchOutcome, SwitchRefusal> refused = await toC;
            release.TrySetResult(true);
            Result<SwitchOutcome, SwitchRefusal> succeeded = await toB;
            Result<SwitchOutcome, SwitchRefusal>[] results = [succeeded, refused];

            results.Count(static result => result.IsSuccess).ShouldBe(1);
            results.Single(static result => result.IsFailure).Error.ShouldBe(SwitchRefusal.MutationInProgress);
        }
        finally
        {
            release.TrySetResult(true);
            _ = await toB;
        }

        List<RefreshTokenFingerprint> fingerprints = [];
        foreach (string directory in new[] { _liveDirectory, Path.Combine(_profilesRoot, "a@example.com"), Path.Combine(_profilesRoot, "b@example.com"), Path.Combine(_profilesRoot, "c@example.com") })
        {
            if (await CredentialFiles.FingerprintAsync(directory, TestContext.Current.CancellationToken) is RefreshTokenFingerprint fingerprint)
            {
                fingerprints.Add(fingerprint);
            }
        }

        fingerprints.Count.ShouldBe(3);
        fingerprints.Distinct().Count().ShouldBe(3);
    }

    [Fact]
    public async Task ARequestAbortedAfterTheParkStillCompletesTheUnpark()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        _cli.AccountAddress = "b@example.com";
        using CancellationTokenSource request = new();
        DelegatingPairStore pairs = new(new FileSystemCredentialPairStore(_liveDirectory, _profilesRoot, TimeProvider.System))
        {
            AfterPark = request.Cancel,
        };

        Result<SwitchOutcome, SwitchRefusal> result = await Switch(pairs: pairs).SwitchToAsync(Email("b@example.com"), request.Token);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.ToString() : "");
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
        (await StateFileEmailAsync()).ShouldBe("b@example.com");
        File.Exists(Path.Combine(_appData, "state", "switch-journal.json")).ShouldBeFalse();
    }

    [Fact]
    public async Task TheOwnerRecordIsReboundWhenTheLivePairRotatesUnderTheSameAccount()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        _cli.AccountAddress = "b@example.com";
        (await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-b-rotated", TestContext.Current.CancellationToken);

        Result<SwitchOutcome, SwitchRefusal> refused = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        refused.Error.ShouldBe(SwitchRefusal.AlreadyOnTarget);
        JsonObject record = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_appData, "state", "live-owner.json"), TestContext.Current.CancellationToken))!.AsObject();
        record["fingerprint"]!.GetValue<string>().ShouldBe(CredentialFiles.Pair("refresh-b-rotated").Fingerprint.Sha256Hex);
        record["email"]!.GetValue<string>().ShouldBe("b@example.com");
    }

    [Fact]
    public async Task AStaleBlockASessionWroteBackIsRepatchedFromTheOwnersProfile()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        _cli.AccountAddress = "b@example.com";
        (await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
        await WriteStateFileAsync("a@example.com", startups: 8);

        IdentityRepair outcome = await Switch().RepairStaleIdentityAsync(TestContext.Current.CancellationToken);

        outcome.ShouldBe(IdentityRepair.Repatched);
        (await StateFileEmailAsync()).ShouldBe("b@example.com");
        JsonNode repaired = JsonNode.Parse(await File.ReadAllTextAsync(_stateFilePath, TestContext.Current.CancellationToken))!;
        repaired["numStartups"]!.GetValue<int>().ShouldBe(8);
        repaired["hasCompletedOnboarding"].ShouldBeNull();
        (await Switch().RepairStaleIdentityAsync(TestContext.Current.CancellationToken)).ShouldBe(IdentityRepair.NotNeeded);
    }

    [Fact]
    public async Task ASwitchLandingBeforeTheWatcherRepairsAStaleBlockRepairsItAndParksTheRealOwner()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        await ParkedProfileAsync("c@example.com", "refresh-c");
        _cli.AccountAddress = "b@example.com";
        (await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
        await WriteStateFileAsync("a@example.com", startups: 8);
        _cli.AccountAddress = "c@example.com";

        Result<SwitchOutcome, SwitchRefusal> result = await Switch().SwitchToAsync(Email("c@example.com"), TestContext.Current.CancellationToken);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.ToString() : "");
        (await CredentialFiles.FingerprintAsync(Path.Combine(_profilesRoot, "b@example.com"), TestContext.Current.CancellationToken))
            .ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
        (await CredentialFiles.FingerprintAsync(Path.Combine(_profilesRoot, "a@example.com"), TestContext.Current.CancellationToken))
            .ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        (await StateFileEmailAsync()).ShouldBe("c@example.com");
    }

    [Fact]
    public async Task AStaleNameWithNoBlockToRestoreIsRefusedWithItsOwnReason()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-b", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("c@example.com", "refresh-c");
        Directory.CreateDirectory(Path.Combine(_appData, "state"));
        JsonObject record = new()
        {
            ["fingerprint"] = CredentialFiles.Pair("refresh-b").Fingerprint.Sha256Hex,
            ["email"] = "b@example.com",
            ["at"] = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        };
        await File.WriteAllTextAsync(Path.Combine(_appData, "state", "live-owner.json"), record.ToJsonString(), TestContext.Current.CancellationToken);

        Result<SwitchOutcome, SwitchRefusal> result = await Switch().SwitchToAsync(Email("c@example.com"), TestContext.Current.CancellationToken);

        result.Error.ShouldBe(SwitchRefusal.LiveNameStale);
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
    }

    [Fact]
    public async Task TheOwnerRecordCarriesTheBlockItRestoresFrom()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        _cli.AccountAddress = "b@example.com";
        (await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
        Directory.Delete(Path.Combine(_profilesRoot, "b@example.com"), recursive: true);
        await WriteStateFileAsync("a@example.com", startups: 8);

        IdentityRepair outcome = await Switch().RepairStaleIdentityAsync(TestContext.Current.CancellationToken);

        outcome.ShouldBe(IdentityRepair.Repatched);
        (await StateFileEmailAsync()).ShouldBe("b@example.com");
    }

    [Fact]
    public async Task ABlockTheCliStampedAfterTheSwitchIsALoginAndIsAdopted()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        _cli.AccountAddress = "b@example.com";
        (await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-c", TestContext.Current.CancellationToken);
        JsonObject fresh = AccountJson("c@example.com");
        fresh["profileFetchedAt"] = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds();
        JsonObject state = new() { ["numStartups"] = 9, ["oauthAccount"] = fresh };
        await File.WriteAllTextAsync(_stateFilePath, state.ToJsonString(), TestContext.Current.CancellationToken);

        IdentityRepair outcome = await Switch().RepairStaleIdentityAsync(TestContext.Current.CancellationToken);

        outcome.ShouldBe(IdentityRepair.NotNeeded);
        (await StateFileEmailAsync()).ShouldBe("c@example.com");
        File.Exists(Path.Combine(_appData, "state", "live-owner.json")).ShouldBeFalse("a login releases the record");
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("""{"fingerprint": 12, "email": ["x"], "at": 5}""")]
    [InlineData("""{"fingerprint": "0000", "email": "a@example.com", "at": 5}""")]
    public async Task ACorruptOwnerRecordNeverFailsTheSwitch(string record)
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        Directory.CreateDirectory(Path.Combine(_appData, "state"));
        await File.WriteAllTextAsync(Path.Combine(_appData, "state", "live-owner.json"), record, TestContext.Current.CancellationToken);
        _cli.AccountAddress = "b@example.com";

        Result<SwitchOutcome, SwitchRefusal> result = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.ToString() : "");
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
    }

    [Fact]
    public async Task AJournaledSwitchWhoseLivePairHasRotatedIsStillCompletedAtStartup()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-b-rotated", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        string folderA = await ParkedProfileAsync("a@example.com", "refresh-a");
        string folderB = Path.Combine(_profilesRoot, "b@example.com");
        Directory.CreateDirectory(folderB);
        await File.WriteAllTextAsync(Path.Combine(folderB, "profile.json"), AccountJson("b@example.com").ToJsonString(), TestContext.Current.CancellationToken);
        SwitchJournal journal = new(_appData);
        await journal.WriteAsync(new SwitchJournalEntry(
            Email("a@example.com"), CredentialFiles.Pair("refresh-a").Fingerprint, folderA,
            Email("b@example.com"), CredentialFiles.Pair("refresh-b").Fingerprint, folderB,
            SwitchStep.Unparked, DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);

        ReconciliationReport report = await Switch().ReconcileAsync(TestContext.Current.CancellationToken);

        report.JournalOutcome.ShouldContain("completed");
        report.SwitchingBlocked.ShouldBeFalse();
        (await StateFileEmailAsync()).ShouldBe("b@example.com");
        JsonNode.Parse(await File.ReadAllTextAsync(_stateFilePath, TestContext.Current.CancellationToken))!["hasCompletedOnboarding"].ShouldBeNull();
        (await journal.ReadOpenAsync(TestContext.Current.CancellationToken)).ShouldBeNull();
        JsonObject record = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_appData, "state", "live-owner.json"), TestContext.Current.CancellationToken))!.AsObject();
        record["fingerprint"]!.GetValue<string>().ShouldBe(CredentialFiles.Pair("refresh-b-rotated").Fingerprint.Sha256Hex);
    }

    [Fact]
    public async Task ASwitchToAFolderStrandedInRecoveryIsRefused()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        Directory.CreateDirectory(Path.Combine(_appData, "recovery"));
        await File.WriteAllTextAsync(
            Path.Combine(_appData, "recovery", "b@example.com.credentials.json"),
            "{}",
            TestContext.Current.CancellationToken);

        Result<SwitchOutcome, SwitchRefusal> result = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        result.Error.ShouldBe(SwitchRefusal.TargetStrandedInRecovery);
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken))
            .ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        (await CredentialFiles.FingerprintAsync(Path.Combine(_profilesRoot, "b@example.com"), TestContext.Current.CancellationToken))
            .ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
    }

    public void Dispose()
    {
        _gate.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string Record(string email) => Path.Combine(_profilesRoot, email, HolderRecordFile.FileName);

    private Task<HolderRecord?> ReadRecordAsync(string email) =>
        HolderRecordFile.ReadAsync(Path.Combine(_profilesRoot, email), TestContext.Current.CancellationToken);

    [Fact]
    public async Task WithTheStoreSharedASwitchRecordsTheIncomingSlotAsWindowsAndClearsTheOutgoingOne()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        await HolderRecordFile.WriteAsync(
            Path.Combine(_profilesRoot, "a@example.com"),
            new HolderRecord(SideName.Windows, CredentialFiles.Pair("refresh-a").Fingerprint, DateTimeOffset.UnixEpoch),
            TestContext.Current.CancellationToken);
        _cli.AccountAddress = "b@example.com";

        Result<SwitchOutcome, SwitchRefusal> result = await Switch(sharedStore: true).SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.ToString() : "");
        HolderRecord? incoming = await ReadRecordAsync("b@example.com");
        incoming!.Side.ShouldBe(SideName.Windows);
        incoming.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
        File.Exists(Record("a@example.com")).ShouldBeFalse();
    }

    [Fact]
    public async Task ASwitchIsRefusedWhenTheAccountItWouldParkIsAlreadyClaimedIntoAMailbox()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        await ClaimIntoTheWslMailboxAsync("a@example.com");
        _cli.AccountAddress = "b@example.com";

        Result<SwitchOutcome, SwitchRefusal> result = await Switch(sharedStore: true).SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        result.Error.ShouldBe(SwitchRefusal.SlotInTransit);
        (await CredentialFiles.FingerprintAsync(_liveDirectory, TestContext.Current.CancellationToken))
            .ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
    }

    [Fact]
    public async Task TheSameMailboxFileRefusesNothingWhenTheStoreIsNotShared()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        await ClaimIntoTheWslMailboxAsync("a@example.com");
        _cli.AccountAddress = "b@example.com";

        Result<SwitchOutcome, SwitchRefusal> result = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.ToString() : "");
    }

    /// <summary>What the coordinator's L2 leaves behind: the account's pair renamed into the other side's mailbox.</summary>
    private async Task ClaimIntoTheWslMailboxAsync(string email)
    {
        string mailbox = FileSystemCredentialPairStore.MailboxPath(_profilesRoot, SideName.Wsl);
        Directory.CreateDirectory(mailbox);
        await File.WriteAllTextAsync(
            Path.Combine(mailbox, FileSystemCredentialPairStore.ClaimedFileName(email)),
            CredentialFiles.Shape("refresh-" + email).ToJsonString(),
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task WithTheStoreNotSharedASwitchWritesNoHolderRecordAtAll()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        _cli.AccountAddress = "b@example.com";

        Result<SwitchOutcome, SwitchRefusal> result = await Switch().SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.ToString() : "");
        Directory.EnumerateFiles(_profilesRoot, HolderRecordFile.FileName, SearchOption.AllDirectories).ShouldBeEmpty();
    }

    [Fact]
    public async Task ASwitchToASlotTheOtherSideHoldsIsRefusedBeforeTheMissingPairIsNoticed()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        string folder = Path.Combine(_profilesRoot, "b@example.com");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "profile.json"), AccountJson("b@example.com").ToJsonString(), TestContext.Current.CancellationToken);
        await HolderRecordFile.WriteAsync(
            folder,
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-b").Fingerprint, DateTimeOffset.UnixEpoch),
            TestContext.Current.CancellationToken);

        Result<SwitchOutcome, SwitchRefusal> result = await Switch(sharedStore: true).SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SwitchRefusal.NoFreeSessionFamily);
    }

    [Fact]
    public async Task TheSameRecordOnASlotThatStillHoldsItsPairDoesNotRefuseTheSwitchBecausePossessionWins()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        string folder = await ParkedProfileAsync("b@example.com", "refresh-b");
        await HolderRecordFile.WriteAsync(
            folder,
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-b").Fingerprint, DateTimeOffset.UnixEpoch),
            TestContext.Current.CancellationToken);
        _cli.AccountAddress = "b@example.com";

        Result<SwitchOutcome, SwitchRefusal> result = await Switch(sharedStore: true).SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.ToString() : "");
        (await ReadRecordAsync("b@example.com"))!.Side.ShouldBe(SideName.Windows);
    }

    [Fact]
    public async Task ASwitchToASlotWithAHandOffInFlightIsRefused()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        string mailbox = FileSystemCredentialPairStore.MailboxPath(_profilesRoot, SideName.Wsl);
        Directory.CreateDirectory(mailbox);
        await File.WriteAllTextAsync(
            Path.Combine(mailbox, FileSystemCredentialPairStore.ClaimedFileName("b@example.com")),
            string.Empty,
            TestContext.Current.CancellationToken);

        Result<SwitchOutcome, SwitchRefusal> result = await Switch(sharedStore: true).SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SwitchRefusal.SlotInTransit);
    }

    [Fact]
    public async Task ACrashBetweenTheRecordWriteAndTheUnparkLeavesASlotReconciliationHeals()
    {
        await CredentialFiles.WriteAsync(_liveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await WriteStateFileAsync("a@example.com");
        await ParkedProfileAsync("b@example.com", "refresh-b");
        DelegatingPairStore crashing = new(new FileSystemCredentialPairStore(_liveDirectory, _profilesRoot, TimeProvider.System))
        {
            BeforeUnpark = static () => throw new IOException("the machine went away"),
        };

        await Should.ThrowAsync<IOException>(() => Switch(pairs: crashing, sharedStore: true).SwitchToAsync(Email("b@example.com"), TestContext.Current.CancellationToken));

        string folder = Path.Combine(_profilesRoot, "b@example.com");
        File.Exists(Path.Combine(folder, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();
        (await ReadRecordAsync("b@example.com")).ShouldNotBeNull();
        SharedStoreSlots slots = new(_profilesRoot, enabled: true, _gate, new NoLoginRunning(), NullLogger<SharedStoreSlots>.Instance);
        SlotSnapshot? reconciled = await slots.ReadAsync(Email("b@example.com"), folder, slotHoldsPair: true, default, TestContext.Current.CancellationToken);
        reconciled!.State.ShouldBe(SlotState.Parked);
        reconciled.StaleRecord.ShouldBeTrue();
    }

    /// <summary>
    /// Forwards to the real store. <see cref="AfterPark"/> is the seam a request
    /// abort needs. <see cref="AfterParkAsync"/> is awaited in that same place,
    /// after the park rename and before this method returns, which is while the
    /// switch still holds the mutation gate and before the unpark.
    /// </summary>
    private sealed class DelegatingPairStore(ICredentialPairStore inner) : ICredentialPairStore
    {
        public Action? AfterPark { get; init; }

        /// <summary>Awaited after the park, still inside the gate, so a test can hold that window open.</summary>
        public Func<Task>? AfterParkAsync { get; init; }

        /// <summary>Runs just before the unpark rename: the seam a crash between the record write and the move needs.</summary>
        public Action? BeforeUnpark { get; init; }

        public Task<CredentialPair?> ReadLiveAsync(CancellationToken cancellationToken) => inner.ReadLiveAsync(cancellationToken);

        public Task<CredentialPair?> ReadParkedAsync(string folderPath, CancellationToken cancellationToken) => inner.ReadParkedAsync(folderPath, cancellationToken);

        public async Task MoveLiveToParkedAsync(string folderPath, CancellationToken cancellationToken)
        {
            await inner.MoveLiveToParkedAsync(folderPath, cancellationToken);
            AfterPark?.Invoke();
            if (AfterParkAsync is not null)
            {
                await AfterParkAsync();
            }
        }

        public Task MoveParkedToLiveAsync(string folderPath, CancellationToken cancellationToken)
        {
            BeforeUnpark?.Invoke();
            return inner.MoveParkedToLiveAsync(folderPath, cancellationToken);
        }

        public Task MoveParkedToQuarantineAsync(string folderPath, string destinationDirectory, CancellationToken cancellationToken) => inner.MoveParkedToQuarantineAsync(folderPath, destinationDirectory, cancellationToken);

        public Task<Result<Unit, string>> WriteParkedAsync(string folderPath, CredentialPair pair, RefreshTokenFingerprint expected, CancellationToken cancellationToken) => inner.WriteParkedAsync(folderPath, pair, expected, cancellationToken);

        public Task<Result<IAsyncDisposable, string>> AcquireRefreshLockAsync(TimeSpan waitBound, CancellationToken cancellationToken) => inner.AcquireRefreshLockAsync(waitBound, cancellationToken);

        public string? FreshLockFileName(TimeSpan maxAge) => inner.FreshLockFileName(maxAge);
    }

    /// <summary>A runner that owns the folders named, and none other.</summary>
    private sealed class NoLoginRunning(params string[] folders) : ILoginSessionRunner
    {
        public Task<Result<LoginSession, string>> StartAsync(AccountEmail email, string folderPath, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Result<LoginSession, string>> SubmitCodeAsync(LoginSessionId id, string code, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public LoginSession? Status(LoginSessionId id) => null;

        public bool IsRunningAgainst(string folderPath) =>
            folders.Contains(Path.GetFullPath(folderPath), StringComparer.OrdinalIgnoreCase);
    }

    private sealed class CannedAuthStatus : IClaudeCliAuthStatus
    {
        public string? AccountAddress { get; set; }

        public bool LoggedIn { get; set; } = true;

        public Task<Result<ClaudeAuthStatus, string>> ReadAsync(string? configDirectory, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Result<ClaudeAuthStatus, string>.Success(new ClaudeAuthStatus(LoggedIn, AccountAddress, "claude.ai", "Personal", "max", null)));
        }
    }
}
