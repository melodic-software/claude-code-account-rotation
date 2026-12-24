using System.Text;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

public sealed class PeerV2SlotTrackingTests
{
    private const string Outgoing = "music@example.com";
    private const string Incoming = "loops@example.com";
    private const string Previous = "prev@example.com";
    private static readonly MachineId _desktopMachine = MachineId.Parse("desktop-01").Value;
    private static readonly MachineId _laptopMachine = MachineId.Parse("laptop-01").Value;

    private static SideName RemoteLocalSide => PeerV2ImportHandler.LocalSideName;

    public static bool OnUnix => !OperatingSystem.IsWindows();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TwoPeerV2ImportsOfSameAccountToLocalAndWslAllocateDistinctSlotsAndAllowBothLocalSwitches()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync(Previous, "refresh-prev-win", Token);
        await harness.ParkedSlotAsync(Incoming, "refresh-loops-win", Token);
        string loopsS2 = Path.Combine(harness.FolderFor(Incoming), SessionFamilyStore.SessionsDirectoryName, "s2");
        Directory.CreateDirectory(loopsS2);
        await CredentialFiles.WriteAsync(loopsS2, "refresh-loops-wsl", Token);

        await harness.IdentifiedSlotAsync(Previous, Token);
        await HolderRecordFile.WriteAsync(
            harness.FolderFor(Previous),
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-prev-wsl").Fingerprint, harness.Clock.GetUtcNow()),
            Token);

        harness.Side.OutgoingEmail = Previous;
        harness.Side.OutgoingRefreshToken = "refresh-prev-wsl";

        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_laptopMachine] = laptopKeys.PublicBundle });
        EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });

        ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(harness.Root, harness.AppData, harness.LiveDirectory) with
        {
            SharedStore = true,
            ProfilesRoot = harness.Store,
            Machine = new MachineConfiguration(_laptopMachine, "Laptop", MachineRole.Peer),
        };
        ClaudeStateFile stateFile = new(harness.StateFilePath);
        using PeerRegistry localPeers = new([new Peer(harness.Side, null, harness.Store)]);
        await using PeerV2ImportHandler handler = new(
            laptopCrypto,
            new PeerV2ImportStorage(harness.Options, stateFile, harness.Gate, localPeers),
            config,
            harness.Clock);

        await ImportAndCommitAsync(handler, desktopCrypto, Outgoing, RemoteLocalSide, "refresh-music-win");

        string musicDefault = harness.FolderFor(Outgoing);
        HolderRecord? winHolder = await HolderRecordFile.ReadAsync(musicDefault, Token);
        winHolder.ShouldNotBeNull();
        winHolder.Side.ShouldBe(SideName.Windows);
        winHolder.SessionFamily.ShouldBeNull();

        await ImportAndCommitAsync(handler, desktopCrypto, Outgoing, SideName.Wsl, "refresh-music-wsl");

        (await HolderRecordFile.ReadAsync(harness.FolderFor(Previous), Token)).ShouldBeNull();
        string musicS2 = Path.Combine(musicDefault, SessionFamilyStore.SessionsDirectoryName, "s2");
        HolderRecord? wslHolder = await HolderRecordFile.ReadAsync(musicS2, Token);
        wslHolder.ShouldNotBeNull();
        wslHolder.Side.ShouldBe(SideName.Wsl);
        wslHolder.SessionFamily.ShouldBe(SessionFamilyId.Parse("s2").Value);

        harness.Side.OutgoingEmail = Outgoing;
        harness.Side.OutgoingRefreshToken = "refresh-music-wsl-rotated";

        FileSystemCredentialPairStore pairs = new(harness.LiveDirectory, harness.Store, harness.Clock);
        ProfileFolderStore profiles = new(harness.Store, NullLogger<ProfileFolderStore>.Instance);
        NoLoginsRunning logins = new();
        SharedStoreSlots slots = new(harness.Store, enabled: true, harness.Gate, logins, NullLogger<SharedStoreSlots>.Instance);
        ManagedLoginPolicyReader policy = new(Path.Combine(harness.Root, "managed-settings.json"), static () => null, static () => null);
        LiveDirectorySwitch localSwitch = new(
            pairs,
            new AccountFiles(
                profiles,
                stateFile,
                slots,
                new RecoveryFiles(harness.Options, pairs, profiles, harness.Quota, NullLogger<RecoveryFiles>.Instance, harness.Clock)),
            new SwitchGuards(harness.Gate, logins, policy, harness.Quota, harness.Options, harness.Clock),
            new SwitchJournal(harness.AppData),
            new StubAuthStatus(Incoming),
            NullLogger<LiveDirectorySwitch>.Instance);
        Result<SwitchOutcome, SwitchRefusal> winSwitched = await localSwitch.SwitchToAsync(new AccountEmail(Incoming), Token);
        winSwitched.IsSuccess.ShouldBeTrue(winSwitched.IsFailure ? winSwitched.Error.ToString() : null);
        File.Exists(Path.Combine(musicDefault, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();

        using WslSwitch wslSwitch = harness.Coordinator();
        Result<WslSwitchOutcome, SwitchRefusal> wslSwitched =
            await wslSwitch.SwitchToAsync(SideName.Wsl, new AccountEmail(Incoming), quarantineForeignFamily: false, Token);

        wslSwitched.IsSuccess.ShouldBeTrue(wslSwitched.IsFailure ? wslSwitched.Error.ToString() : null);
        wslSwitched.Value.ParkedAs.ShouldBe(new AccountEmail(Outgoing));
        wslSwitched.Value.QuarantinedAt.ShouldBeNull();
        File.Exists(Path.Combine(musicS2, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();
        (await HolderRecordFile.ReadAsync(musicS2, Token)).ShouldBeNull();
        (await CredentialFiles.FingerprintAsync(musicDefault, Token)).ShouldBe(CredentialFiles.Pair("refresh-music-win").Fingerprint);
        (await CredentialFiles.FingerprintAsync(musicS2, Token)).ShouldBe(CredentialFiles.Pair("refresh-music-wsl-rotated").Fingerprint);
    }

    [Fact]
    public async Task PeerV2ImportToLocalSideAllocatesSecondarySlotWhenDefaultIsAlreadyParked()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync(Previous, "refresh-prev", Token);
        RefreshTokenFingerprint parkedDefault = await harness.ParkedSlotAsync(Outgoing, "refresh-music-parked", Token);

        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_laptopMachine] = laptopKeys.PublicBundle });
        EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });

        ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(harness.Root, harness.AppData, harness.LiveDirectory) with
        {
            SharedStore = true,
            ProfilesRoot = harness.Store,
            Machine = new MachineConfiguration(_laptopMachine, "Laptop", MachineRole.Peer),
        };
        ClaudeStateFile stateFile = new(harness.StateFilePath);
        using PeerRegistry localPeers = new([]);
        await using PeerV2ImportHandler handler = new(
            laptopCrypto,
            new PeerV2ImportStorage(harness.Options, stateFile, harness.Gate, localPeers),
            config,
            harness.Clock);

        await ImportAndCommitAsync(handler, desktopCrypto, Outgoing, RemoteLocalSide, "refresh-music-remote");

        (await CredentialFiles.FingerprintAsync(harness.FolderFor(Outgoing), Token)).ShouldBe(parkedDefault);
        string musicS2 = Path.Combine(harness.FolderFor(Outgoing), SessionFamilyStore.SessionsDirectoryName, "s2");
        HolderRecord? s2Holder = await HolderRecordFile.ReadAsync(musicS2, Token);
        s2Holder.ShouldNotBeNull();
        s2Holder.Side.ShouldBe(SideName.Windows);
        s2Holder.SessionFamily.ShouldBe(SessionFamilyId.Parse("s2").Value);

        LiveOwner? owner = await new LiveOwnerRecord(harness.AppData, harness.Clock, NullLogger.Instance)
            .ResolveAsync(CredentialFiles.Pair("refresh-music-remote").Fingerprint, await stateFile.ReadAccountBlockAsync(Token), Token);
        owner.ShouldNotBeNull();
        owner.SessionFamily.ShouldBe(SessionFamilyId.Parse("s2").Value);
    }

    [Fact]
    public async Task StartupReceiptBackfillHealsUntrackedLiveWslSessionIntoFreeSecondarySlot()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync(Incoming, "refresh-loops-win", Token);
        RefreshTokenFingerprint parkedDefault = await harness.ParkedSlotAsync(Outgoing, "refresh-music-win", Token);
        harness.Side.OutgoingEmail = Outgoing;
        harness.Side.OutgoingRefreshToken = "refresh-music-wsl-rotated";

        PeerV2ImportReceiptStore receiptStore = new(harness.AppData);
        await receiptStore.RecordAsync(
            new PeerV2ImportReceipt(
                _desktopMachine,
                new AccountEmail(Outgoing),
                SideName.Wsl,
                CredentialFiles.Pair("refresh-music-wsl-initial").Fingerprint,
                null,
                null,
                null,
                harness.Clock.GetUtcNow().AddHours(-12)),
            Token);

        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });
        ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(harness.Root, harness.AppData, harness.LiveDirectory) with
        {
            SharedStore = true,
            ProfilesRoot = harness.Store,
            Machine = new MachineConfiguration(_laptopMachine, "Laptop", MachineRole.Peer),
        };
        ClaudeStateFile stateFile = new(harness.StateFilePath);
        using PeerRegistry localPeers = new([new Peer(harness.Side, null, harness.Store)]);
        await using PeerV2ImportHandler handler = new(
            laptopCrypto,
            new PeerV2ImportStorage(harness.Options, stateFile, harness.Gate, localPeers),
            config,
            harness.Clock);

        int healed = await handler.ReconcileUntrackedReceiptHoldersAsync(Token);

        healed.ShouldBe(1);
        (await CredentialFiles.FingerprintAsync(harness.FolderFor(Outgoing), Token)).ShouldBe(parkedDefault);
        string musicS2 = Path.Combine(harness.FolderFor(Outgoing), SessionFamilyStore.SessionsDirectoryName, "s2");
        HolderRecord? healedHolder = await HolderRecordFile.ReadAsync(musicS2, Token);
        healedHolder.ShouldNotBeNull();
        healedHolder.Side.ShouldBe(SideName.Wsl);
        healedHolder.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-music-wsl-rotated").Fingerprint);
        healedHolder.SessionFamily.ShouldBe(SessionFamilyId.Parse("s2").Value);
    }

    [Fact]
    public async Task PeerV2ImportSkipsSecondarySlotReservedByPendingSessionLogin()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync(Previous, "refresh-prev", Token);
        _ = await harness.ParkedSlotAsync(Outgoing, "refresh-music-parked", Token);
        string reservedS2 = Path.Combine(harness.FolderFor(Outgoing), SessionFamilyStore.SessionsDirectoryName, "s2");

        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_laptopMachine] = laptopKeys.PublicBundle });
        EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });

        ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(harness.Root, harness.AppData, harness.LiveDirectory) with
        {
            SharedStore = true,
            ProfilesRoot = harness.Store,
            Machine = new MachineConfiguration(_laptopMachine, "Laptop", MachineRole.Peer),
        };
        ClaudeStateFile stateFile = new(harness.StateFilePath);
        using PeerRegistry localPeers = new([]);
        await using PeerV2ImportHandler handler = new(
            laptopCrypto,
            new PeerV2ImportStorage(harness.Options, stateFile, harness.Gate, localPeers)
            {
                Logins = new StubRunningLogins(reservedS2),
            },
            config,
            harness.Clock);

        await ImportAndCommitAsync(handler, desktopCrypto, Outgoing, RemoteLocalSide, "refresh-music-remote");

        Directory.Exists(reservedS2).ShouldBeFalse();
        string musicS3 = Path.Combine(harness.FolderFor(Outgoing), SessionFamilyStore.SessionsDirectoryName, "s3");
        HolderRecord? s3Holder = await HolderRecordFile.ReadAsync(musicS3, Token);
        s3Holder.ShouldNotBeNull();
        s3Holder.Side.ShouldBe(SideName.Windows);
        s3Holder.SessionFamily.ShouldBe(SessionFamilyId.Parse("s3").Value);
    }

    [Fact]
    public async Task PeerV2ImportPreservesOccupiedDefaultHolderWhenAllEightSlotsAreFull()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync(Previous, "refresh-prev", Token);
        string musicDefault = harness.FolderFor(Outgoing);
        Directory.CreateDirectory(musicDefault);
        RefreshTokenFingerprint existingDefaultFp = CredentialFiles.Pair("refresh-existing-default").Fingerprint;
        await HolderRecordFile.WriteAsync(
            musicDefault,
            new HolderRecord(SideName.Wsl, existingDefaultFp, harness.Clock.GetUtcNow()),
            Token);
        for (int index = 2; index <= MultiSessionPolicy.MaxFamiliesPerAccount; index++)
        {
            string secondary = Path.Combine(musicDefault, SessionFamilyStore.SessionsDirectoryName, "s" + index);
            Directory.CreateDirectory(secondary);
            await CredentialFiles.WriteAsync(secondary, "refresh-s" + index, Token);
        }

        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_laptopMachine] = laptopKeys.PublicBundle });
        EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });

        ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(harness.Root, harness.AppData, harness.LiveDirectory) with
        {
            SharedStore = true,
            ProfilesRoot = harness.Store,
            Machine = new MachineConfiguration(_laptopMachine, "Laptop", MachineRole.Peer),
        };
        ClaudeStateFile stateFile = new(harness.StateFilePath);
        using PeerRegistry localPeers = new([]);
        await using PeerV2ImportHandler handler = new(
            laptopCrypto,
            new PeerV2ImportStorage(harness.Options, stateFile, harness.Gate, localPeers),
            config,
            harness.Clock);

        await ImportAndCommitAsync(handler, desktopCrypto, Outgoing, RemoteLocalSide, "refresh-music-ninth");

        HolderRecord? preserved = await HolderRecordFile.ReadAsync(musicDefault, Token);
        preserved.ShouldNotBeNull();
        preserved.Side.ShouldBe(SideName.Wsl);
        preserved.Fingerprint.ShouldBe(existingDefaultFp);
    }

    [Fact(SkipUnless = nameof(OnUnix), Skip = "Directory symbolic links need no privilege on Unix")]
    public async Task PeerV2ImportRefusesIncomingAccountFolderThatIsASymlinkBeforeSwapping()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync(Previous, "refresh-prev", Token);
        string outside = Path.Combine(harness.Root, "outside");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(harness.FolderFor(Outgoing), outside);

        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_laptopMachine] = laptopKeys.PublicBundle });
        EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });

        ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(harness.Root, harness.AppData, harness.LiveDirectory) with
        {
            SharedStore = true,
            ProfilesRoot = harness.Store,
            Machine = new MachineConfiguration(_laptopMachine, "Laptop", MachineRole.Peer),
        };
        ClaudeStateFile stateFile = new(harness.StateFilePath);
        using PeerRegistry localPeers = new([]);
        await using PeerV2ImportHandler handler = new(
            laptopCrypto,
            new PeerV2ImportStorage(harness.Options, stateFile, harness.Gate, localPeers),
            config,
            harness.Clock);

        byte[] incomingBytes = Encoding.UTF8.GetBytes(CredentialFiles.Shape("refresh-music-link").ToJsonString());
        RefreshTokenFingerprint incomingFp = CredentialFiles.Pair("refresh-music-link").Fingerprint;
        byte[] aad = PeerV2Protocol.ImportAad(Outgoing, RemoteLocalSide.Value, incomingFp.Sha256Hex);
        PeerV2Protocol.PeerV2ImportRequestBody body = new()
        {
            Email = Outgoing,
            TargetSide = RemoteLocalSide.Value,
            Fingerprint = incomingFp.Sha256Hex,
            Account = AppFactory.AccountJson(Outgoing),
            SealedCredentials = PeerV2Protocol.ToWire(desktopCrypto.Seal(incomingBytes, _laptopMachine, aad).Value),
        };

        Result<PeerV2Protocol.PeerV2ImportAnswerView, string> imported = await handler.ImportAsync(_desktopMachine, body, Token);

        imported.IsFailure.ShouldBeTrue();
        (await CredentialFiles.FingerprintAsync(harness.LiveDirectory, Token)).ShouldBe(CredentialFiles.Pair("refresh-prev").Fingerprint);
        (await stateFile.ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(Previous);
        File.Exists(HolderRecordFile.PathIn(outside)).ShouldBeFalse();
    }

    [Fact(SkipUnless = nameof(OnUnix), Skip = "Directory symbolic links need no privilege on Unix")]
    public async Task PeerV2ImportSkipsSymlinkedSecondarySlotAndAllocatesNextCleanSlot()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync(Previous, "refresh-prev", Token);
        _ = await harness.ParkedSlotAsync(Outgoing, "refresh-music-parked", Token);

        string outside = Path.Combine(harness.Root, "outside-s2");
        Directory.CreateDirectory(outside);
        string sessionsRoot = Path.Combine(harness.FolderFor(Outgoing), SessionFamilyStore.SessionsDirectoryName);
        Directory.CreateDirectory(sessionsRoot);
        Directory.CreateSymbolicLink(Path.Combine(sessionsRoot, "s2"), outside);

        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_laptopMachine] = laptopKeys.PublicBundle });
        EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });

        ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(harness.Root, harness.AppData, harness.LiveDirectory) with
        {
            SharedStore = true,
            ProfilesRoot = harness.Store,
            Machine = new MachineConfiguration(_laptopMachine, "Laptop", MachineRole.Peer),
        };
        ClaudeStateFile stateFile = new(harness.StateFilePath);
        using PeerRegistry localPeers = new([]);
        await using PeerV2ImportHandler handler = new(
            laptopCrypto,
            new PeerV2ImportStorage(harness.Options, stateFile, harness.Gate, localPeers),
            config,
            harness.Clock);

        await ImportAndCommitAsync(handler, desktopCrypto, Outgoing, RemoteLocalSide, "refresh-music-remote");

        File.Exists(HolderRecordFile.PathIn(outside)).ShouldBeFalse();
        string musicS3 = Path.Combine(sessionsRoot, "s3");
        HolderRecord? s3Holder = await HolderRecordFile.ReadAsync(musicS3, Token);
        s3Holder.ShouldNotBeNull();
        s3Holder.Side.ShouldBe(SideName.Windows);
        s3Holder.SessionFamily.ShouldBe(SessionFamilyId.Parse("s3").Value);
    }

    [Fact(SkipUnless = nameof(OnUnix), Skip = "Directory symbolic links need no privilege on Unix")]
    public async Task PendingPatchRecoveryCompletesStatePatchEvenWhenIncomingProfileFolderIsALink()
    {
        using WslSwitchHarness harness = new();
        await CredentialFiles.WriteAsync(harness.LiveDirectory, "refresh-music-swapped", Token);
        await File.WriteAllTextAsync(
            harness.StateFilePath,
            System.Text.Json.JsonSerializer.Serialize(new { oauthAccount = AppFactory.AccountJson(Previous) }),
            Token);

        string outside = Path.Combine(harness.Root, "outside-recovery");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(harness.FolderFor(Outgoing), outside);

        PeerV2PendingPatchStore patchStore = new(harness.AppData);
        await patchStore.WriteAsync(
            new PeerV2PendingPatch(
                new AccountEmail(Outgoing),
                RemoteLocalSide,
                CredentialFiles.Pair("refresh-music-swapped").Fingerprint,
                AppFactory.AccountJson(Outgoing),
                new AccountEmail(Previous))
            {
                Caller = _desktopMachine,
                OutgoingFingerprint = CredentialFiles.Pair("refresh-prev").Fingerprint,
                Swapped = true,
            },
            Token);

        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });
        ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(harness.Root, harness.AppData, harness.LiveDirectory) with
        {
            SharedStore = true,
            ProfilesRoot = harness.Store,
            Machine = new MachineConfiguration(_laptopMachine, "Laptop", MachineRole.Peer),
        };
        ClaudeStateFile stateFile = new(harness.StateFilePath);
        using PeerRegistry localPeers = new([]);
        await using PeerV2ImportHandler handler = new(
            laptopCrypto,
            new PeerV2ImportStorage(harness.Options, stateFile, harness.Gate, localPeers),
            config,
            harness.Clock);

        Result<string, string> recovered = await handler.RecoverPendingPatchAsync(Token);

        recovered.IsSuccess.ShouldBeTrue(recovered.IsFailure ? recovered.Error : null);
        patchStore.Exists.ShouldBeFalse();
        (await stateFile.ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(Outgoing);
        File.Exists(HolderRecordFile.PathIn(outside)).ShouldBeFalse();
    }

    private static async Task ImportAndCommitAsync(
        PeerV2ImportHandler handler,
        EcdsaEcdhPeerCrypto desktopCrypto,
        string email,
        SideName targetSide,
        string refreshToken)
    {
        byte[] incomingBytes = Encoding.UTF8.GetBytes(CredentialFiles.Shape(refreshToken).ToJsonString());
        RefreshTokenFingerprint incomingFp = CredentialFiles.Pair(refreshToken).Fingerprint;
        byte[] aad = PeerV2Protocol.ImportAad(email, targetSide.Value, incomingFp.Sha256Hex);
        PeerV2Protocol.PeerV2ImportRequestBody body = new()
        {
            Email = email,
            TargetSide = targetSide.Value,
            Fingerprint = incomingFp.Sha256Hex,
            Account = AppFactory.AccountJson(email),
            SealedCredentials = PeerV2Protocol.ToWire(desktopCrypto.Seal(incomingBytes, _laptopMachine, aad).Value),
        };

        Result<PeerV2Protocol.PeerV2ImportAnswerView, string> imported = await handler.ImportAsync(_desktopMachine, body, Token);
        imported.IsSuccess.ShouldBeTrue(imported.IsFailure ? imported.Error : null);

        Result<PeerV2Protocol.PeerV2CommitResultView, string> committed = await handler.CommitAsync(
            _desktopMachine,
            new PeerV2Protocol.PeerV2CommitBody { Email = email, TargetSide = targetSide.Value },
            Token);
        committed.IsSuccess.ShouldBeTrue(committed.IsFailure ? committed.Error : null);
    }

    private sealed class StubAuthStatus(string email) : IClaudeCliAuthStatus
    {
        public Task<Result<ClaudeAuthStatus, string>> ReadAsync(string? configDirectory, CancellationToken cancellationToken) =>
            Task.FromResult(Result<ClaudeAuthStatus, string>.Success(new ClaudeAuthStatus(LoggedIn: true, Email: email, AuthMethod: "oauth", OrganizationName: null, SubscriptionType: "max", ProjectsDirectory: null)));
    }

    private sealed class StubRunningLogins(string reservedFolder) : ILoginSessionRunner
    {
        public Task<Result<LoginSession, string>> StartAsync(AccountEmail email, string folderPath, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Result<LoginSession, string>> SubmitCodeAsync(LoginSessionId id, string code, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public LoginSession? Status(LoginSessionId id) => null;

        public bool IsRunningAgainst(string folderPath) =>
            string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(reservedFolder)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
}
