using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Endpoints;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

public sealed class PeerV2ImportRecoveryTests
{
    private const string Outgoing = "a@example.com";
    private const string Incoming = "b@example.com";
    private static readonly MachineId _desktopMachine = MachineId.Parse("desktop-01").Value;
    private static readonly MachineId _laptopMachine = MachineId.Parse("laptop-01").Value;

    private static SideName RemoteLocalSide => OperatingSystem.IsWindows() ? SideName.Windows : new SideName("local");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PreSwapPendingPatchMarkerIsDiscardedWithoutOverwritingStateFileOrReportingImported()
    {
        string root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        try
        {
            string live = Path.Combine(root, "live");
            string profiles = Path.Combine(root, "profiles");
            string appData = Path.Combine(root, "appdata");
            string statePath = Path.Combine(root, ".claude.json");
            Directory.CreateDirectory(live);
            Directory.CreateDirectory(profiles);
            Directory.CreateDirectory(appData);
            await CredentialFiles.WriteAsync(live, "refresh-a", Token);
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(new { oauthAccount = AppFactory.AccountJson(Outgoing) }), Token);

            string leftoverStaging = Path.Combine(live, StagedImportCredentialPairStore.StagingFileName);
            await File.WriteAllTextAsync(leftoverStaging, CredentialFiles.Shape("refresh-b").ToJsonString(), Token);

            PeerV2PendingPatchStore store = new(appData);
            await store.WriteAsync(
                new PeerV2PendingPatch(
                    new AccountEmail(Incoming),
                    RemoteLocalSide,
                    CredentialFiles.Pair("refresh-b").Fingerprint,
                    AppFactory.AccountJson(Incoming),
                    new AccountEmail(Outgoing))
                {
                    Caller = _desktopMachine,
                    OutgoingFingerprint = CredentialFiles.Pair("refresh-a").Fingerprint,
                    OutgoingAccount = AppFactory.AccountJson(Outgoing),
                },
                Token);

            using var desktopKeys = PeerKeyMaterial.Generate();
            using var laptopKeys = PeerKeyMaterial.Generate();
            EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });
            using CredentialMutationGate gate = new();
            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 4, 0, 0, TimeSpan.Zero));
            SwitchOptions options = new(live, statePath, profiles, appData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
            ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(root, appData, live);
            using PeerRegistry localPeers = new([]);

            await using PeerV2ImportHandler handler = new(
                laptopCrypto,
                new PeerV2ImportStorage(options, new ClaudeStateFile(statePath), gate, localPeers),
                config,
                clock);

            Result<PeerV2Protocol.PeerV2ImportStatusView, string> status =
                await handler.StatusAsync(_desktopMachine, new AccountEmail(Incoming), RemoteLocalSide, Token);
            status.IsSuccess.ShouldBeTrue(status.IsFailure ? status.Error : null);
            status.Value.Imported.ShouldBeFalse();
            handler.HasPendingWork.ShouldBeFalse();
            store.Exists.ShouldBeFalse();
            File.Exists(leftoverStaging).ShouldBeFalse();
            (await new ClaudeStateFile(statePath).ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(Outgoing);

            Result<PeerV2Protocol.PeerV2CommitResultView, string> commit = await handler.CommitAsync(
                _desktopMachine,
                new PeerV2Protocol.PeerV2CommitBody { Email = Incoming, TargetSide = RemoteLocalSide.Value },
                Token);
            commit.IsFailure.ShouldBeTrue();
            (await new ClaudeStateFile(statePath).ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(Outgoing);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AbandonedPeerImportActivelyUnwindsAndReleasesLocksAtCommitBudget()
    {
        string root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        try
        {
            string live = Path.Combine(root, "live");
            string profiles = Path.Combine(root, "profiles");
            string appData = Path.Combine(root, "appdata");
            string statePath = Path.Combine(root, ".claude.json");
            Directory.CreateDirectory(live);
            Directory.CreateDirectory(profiles);
            Directory.CreateDirectory(appData);
            await CredentialFiles.WriteAsync(live, "refresh-a", Token);
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(new { oauthAccount = AppFactory.AccountJson(Outgoing) }), Token);

            using var desktopKeys = PeerKeyMaterial.Generate();
            using var laptopKeys = PeerKeyMaterial.Generate();
            EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_laptopMachine] = laptopKeys.PublicBundle });
            EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });
            using CredentialMutationGate gate = new();
            TimerClock clock = new(new DateTimeOffset(2026, 12, 20, 4, 0, 0, TimeSpan.Zero));
            SwitchOptions options = new(live, statePath, profiles, appData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
            ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(root, appData, live);
            using PeerRegistry localPeers = new([]);

            await using PeerV2ImportHandler handler = new(
                laptopCrypto,
                new PeerV2ImportStorage(options, new ClaudeStateFile(statePath), gate, localPeers),
                config,
                clock);

            byte[] incomingBytes = Encoding.UTF8.GetBytes(CredentialFiles.Shape("refresh-b").ToJsonString());
            RefreshTokenFingerprint incomingFp = CredentialFiles.Pair("refresh-b").Fingerprint;
            byte[] aad = PeerV2Protocol.ImportAad(Incoming, RemoteLocalSide.Value, incomingFp.Sha256Hex);
            PeerV2Protocol.PeerV2ImportRequestBody importBody = new()
            {
                Email = Incoming,
                TargetSide = RemoteLocalSide.Value,
                Fingerprint = incomingFp.Sha256Hex,
                Account = AppFactory.AccountJson(Incoming),
                SealedCredentials = PeerV2Protocol.ToWire(desktopCrypto.Seal(incomingBytes, _laptopMachine, aad).Value),
            };

            Result<PeerV2Protocol.PeerV2ImportAnswerView, string> imported = await handler.ImportAsync(_desktopMachine, importBody, Token);
            imported.IsSuccess.ShouldBeTrue(imported.IsFailure ? imported.Error : null);
            handler.HasPendingWork.ShouldBeTrue();
            string stagingPath = Path.Combine(live, StagedImportCredentialPairStore.StagingFileName);
            File.Exists(stagingPath).ShouldBeTrue();
            Directory.Exists(Path.Combine(live, OAuthRefreshLock.DirectoryName)).ShouldBeTrue();
            await Should.ThrowAsync<TimeoutException>(() => gate.AcquireAsync(TimeSpan.Zero, Token));

            clock.Advance(handler.CommitBudget);

            handler.HasPendingWork.ShouldBeFalse();
            File.Exists(stagingPath).ShouldBeFalse();
            Directory.Exists(Path.Combine(live, OAuthRefreshLock.DirectoryName)).ShouldBeFalse();

            using IDisposable gatePermit = await gate.AcquireAsync(TimeSpan.Zero, Token);
            gatePermit.ShouldNotBeNull();

            OAuthRefreshLock probeRefreshLock = new(live, clock);
            Result<IAsyncDisposable, string> lockReacquired = await probeRefreshLock.AcquireAsync(TimeSpan.Zero, Token);
            lockReacquired.IsSuccess.ShouldBeTrue(lockReacquired.IsFailure ? lockReacquired.Error : null);
            await lockReacquired.Value.DisposeAsync();

            Result<PeerV2Protocol.PeerV2CommitResultView, string> lateCommit = await handler.CommitAsync(
                _desktopMachine,
                new PeerV2Protocol.PeerV2CommitBody { Email = Incoming, TargetSide = RemoteLocalSide.Value },
                Token);
            lateCommit.IsFailure.ShouldBeTrue();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task RemoteWindowsHolderIsClassifiedHeldElsewhereNeverDroppedAsStaleAndBlocksPlainLogin()
    {
        await using AppFactory factory = new(sharedStore: true);
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(provider => new SharedStoreSlots(
                factory.ProfilesRoot,
                enabled: true,
                provider.GetRequiredService<CredentialMutationGate>(),
                provider.GetRequiredService<ILoginSessionRunner>(),
                NullLogger<SharedStoreSlots>.Instance)
            {
                LocalMachine = _desktopMachine,
            }));
        };

        AccountEmail remoteAccount = new(Incoming);
        string folder = Path.Combine(factory.ProfilesRoot, ProfileFolderName.FromEmail(remoteAccount));
        Directory.CreateDirectory(folder);
        RefreshTokenFingerprint remoteFp = CredentialFiles.Pair("refresh-remote").Fingerprint;
        await HolderRecordFile.WriteAsync(folder, new HolderRecord(SideName.Windows, remoteFp, factory.Clock.GetUtcNow(), _laptopMachine), Token);

        SharedStoreSlots slots = factory.Services.GetRequiredService<SharedStoreSlots>();
        WindowsHold emptyLive = new(Account: null, Fingerprint: null);

        SlotSnapshot? snapshot = await slots.ReadAsync(remoteAccount, folder, slotHoldsPair: false, emptyLive, Token);
        snapshot.ShouldNotBeNull();
        snapshot.State.ShouldBe(SlotState.HeldElsewhere);
        snapshot.StaleRecord.ShouldBeFalse();

        await slots.DropStaleRecordAsync(remoteAccount, folder, snapshot, emptyLive, Token);
        HolderRecord? stillPresent = await HolderRecordFile.ReadAsync(folder, Token);
        stillPresent.ShouldNotBeNull();
        stillPresent.Machine.ShouldBe(_laptopMachine);
        stillPresent.Side.ShouldBe(SideName.Windows);

        SharedStoreSlots slotsWithoutLocalMachine = new(
            factory.ProfilesRoot,
            enabled: true,
            factory.Services.GetRequiredService<CredentialMutationGate>(),
            factory.Services.GetRequiredService<ILoginSessionRunner>(),
            NullLogger<SharedStoreSlots>.Instance);
        SlotSnapshot? nullLocalSnapshot = await slotsWithoutLocalMachine.ReadAsync(remoteAccount, folder, slotHoldsPair: false, emptyLive, Token);
        nullLocalSnapshot.ShouldNotBeNull();
        nullLocalSnapshot.State.ShouldBe(SlotState.HeldElsewhere);
        nullLocalSnapshot.StaleRecord.ShouldBeFalse();

        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage add = await client.PostAsJsonAsync(
            new Uri("/api/accounts", UriKind.Relative),
            new { email = Incoming },
            Token);
        add.StatusCode.ShouldBe(HttpStatusCode.OK);

        using HttpResponseMessage login = await client.PostAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(Incoming) + "/login", UriKind.Relative),
            content: null,
            Token);
        login.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        string loginBody = await login.Content.ReadAsStringAsync(Token);
        loginBody.ShouldContain("HeldByOtherSide");
    }

    [Fact]
    public async Task ReturnHandOffWithSameFingerprintAfterAccountLeftIsNotShortCircuitedByLastCompleted()
    {
        string root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        try
        {
            string live = Path.Combine(root, "live");
            string profiles = Path.Combine(root, "profiles");
            string appData = Path.Combine(root, "appdata");
            string statePath = Path.Combine(root, ".claude.json");
            Directory.CreateDirectory(live);
            Directory.CreateDirectory(profiles);
            Directory.CreateDirectory(appData);
            await CredentialFiles.WriteAsync(live, "refresh-a", Token);
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(new { oauthAccount = AppFactory.AccountJson(Outgoing) }), Token);

            using var desktopKeys = PeerKeyMaterial.Generate();
            using var laptopKeys = PeerKeyMaterial.Generate();
            EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_laptopMachine] = laptopKeys.PublicBundle });
            EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });
            using CredentialMutationGate gate = new();
            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 4, 0, 0, TimeSpan.Zero));
            SwitchOptions options = new(live, statePath, profiles, appData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
            ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(root, appData, live);
            using PeerRegistry localPeers = new([]);

            await using PeerV2ImportHandler handler = new(
                laptopCrypto,
                new PeerV2ImportStorage(options, new ClaudeStateFile(statePath), gate, localPeers),
                config,
                clock);

            byte[] incomingBytes = Encoding.UTF8.GetBytes(CredentialFiles.Shape("refresh-b").ToJsonString());
            RefreshTokenFingerprint incomingFp = CredentialFiles.Pair("refresh-b").Fingerprint;
            byte[] aad = PeerV2Protocol.ImportAad(Incoming, RemoteLocalSide.Value, incomingFp.Sha256Hex);
            PeerV2Protocol.PeerV2ImportRequestBody importBody = new()
            {
                Email = Incoming,
                TargetSide = RemoteLocalSide.Value,
                Fingerprint = incomingFp.Sha256Hex,
                Account = AppFactory.AccountJson(Incoming),
                SealedCredentials = PeerV2Protocol.ToWire(desktopCrypto.Seal(incomingBytes, _laptopMachine, aad).Value),
            };
            PeerV2Protocol.PeerV2CommitBody commitBody = new() { Email = Incoming, TargetSide = RemoteLocalSide.Value };

            Result<PeerV2Protocol.PeerV2ImportAnswerView, string> firstImport = await handler.ImportAsync(_desktopMachine, importBody, Token);
            firstImport.IsSuccess.ShouldBeTrue(firstImport.IsFailure ? firstImport.Error : null);
            firstImport.Value.AlreadyImported.ShouldBeFalse();

            Result<PeerV2Protocol.PeerV2CommitResultView, string> firstCommit = await handler.CommitAsync(_desktopMachine, commitBody, Token);
            firstCommit.IsSuccess.ShouldBeTrue(firstCommit.IsFailure ? firstCommit.Error : null);

            await CredentialFiles.WriteAsync(live, "refresh-a", Token);
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(new { oauthAccount = AppFactory.AccountJson(Outgoing) }), Token);
            await new LiveOwnerRecord(appData, clock, NullLogger.Instance).WriteAsync(
                CredentialFiles.Pair("refresh-a").Fingerprint,
                new AccountEmail(Outgoing),
                OAuthAccountBlock.FromJson(AppFactory.AccountJson(Outgoing)),
                Token);

            Result<PeerV2Protocol.PeerV2CommitResultView, string> staleCommit = await handler.CommitAsync(_desktopMachine, commitBody, Token);
            staleCommit.IsFailure.ShouldBeTrue();

            Result<PeerV2Protocol.PeerV2ImportAnswerView, string> returnImport = await handler.ImportAsync(_desktopMachine, importBody, Token);
            returnImport.IsSuccess.ShouldBeTrue(returnImport.IsFailure ? returnImport.Error : null);
            returnImport.Value.AlreadyImported.ShouldBeFalse();
            returnImport.Value.Outgoing.ShouldBe(Outgoing);
            returnImport.Value.ExportedFingerprint.ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint.Sha256Hex);

            Result<PeerV2Protocol.PeerV2CommitResultView, string> returnCommit = await handler.CommitAsync(_desktopMachine, commitBody, Token);
            returnCommit.IsSuccess.ShouldBeTrue(returnCommit.IsFailure ? returnCommit.Error : null);
            returnCommit.Value.AlreadyImported.ShouldBeFalse();

            CredentialPair? liveNow = await StagedImportCredentialPairStore.ReadFreshAsync(
                Path.Combine(live, FileSystemCredentialPairStore.FileName), Token);
            liveNow.ShouldNotBeNull();
            liveNow.Fingerprint.ShouldBe(incomingFp);
            (await new ClaudeStateFile(statePath).ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(Incoming);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CommitAndPostSwapRecoveryBothUpdateLiveOwnerRecordToIncomingAccount()
    {
        string root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        try
        {
            string live = Path.Combine(root, "live");
            string profiles = Path.Combine(root, "profiles");
            string appData = Path.Combine(root, "appdata");
            string statePath = Path.Combine(root, ".claude.json");
            Directory.CreateDirectory(live);
            Directory.CreateDirectory(profiles);
            Directory.CreateDirectory(appData);
            await CredentialFiles.WriteAsync(live, "refresh-a", Token);
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(new { oauthAccount = AppFactory.AccountJson(Outgoing) }), Token);

            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 5, 0, 0, TimeSpan.Zero));
            LiveOwnerRecord liveOwner = new(appData, clock, NullLogger.Instance);
            await liveOwner.WriteAsync(
                CredentialFiles.Pair("refresh-a").Fingerprint,
                new AccountEmail(Outgoing),
                OAuthAccountBlock.FromJson(AppFactory.AccountJson(Outgoing)),
                Token);

            using var desktopKeys = PeerKeyMaterial.Generate();
            using var laptopKeys = PeerKeyMaterial.Generate();
            EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_laptopMachine] = laptopKeys.PublicBundle });
            EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });
            using CredentialMutationGate gate = new();
            SwitchOptions options = new(live, statePath, profiles, appData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
            ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(root, appData, live);
            using PeerRegistry localPeers = new([]);

            await using PeerV2ImportHandler handler = new(
                laptopCrypto,
                new PeerV2ImportStorage(options, new ClaudeStateFile(statePath), gate, localPeers),
                config,
                clock);

            byte[] incomingBytes = Encoding.UTF8.GetBytes(CredentialFiles.Shape("refresh-b").ToJsonString());
            RefreshTokenFingerprint incomingFp = CredentialFiles.Pair("refresh-b").Fingerprint;
            byte[] aad = PeerV2Protocol.ImportAad(Incoming, RemoteLocalSide.Value, incomingFp.Sha256Hex);
            PeerV2Protocol.PeerV2ImportRequestBody importBody = new()
            {
                Email = Incoming,
                TargetSide = RemoteLocalSide.Value,
                Fingerprint = incomingFp.Sha256Hex,
                Account = AppFactory.AccountJson(Incoming),
                SealedCredentials = PeerV2Protocol.ToWire(desktopCrypto.Seal(incomingBytes, _laptopMachine, aad).Value),
            };

            (await handler.ImportAsync(_desktopMachine, importBody, Token)).IsSuccess.ShouldBeTrue();
            (await handler.CommitAsync(_desktopMachine, new PeerV2Protocol.PeerV2CommitBody { Email = Incoming, TargetSide = RemoteLocalSide.Value }, Token)).IsSuccess.ShouldBeTrue();

            LiveOwner? afterCommit = await liveOwner.ResolveAsync(incomingFp, OAuthAccountBlock.FromJson(AppFactory.AccountJson(Incoming)), Token);
            afterCommit.ShouldNotBeNull();
            afterCommit.Email.Value.ShouldBe(Incoming);
            afterCommit.FingerprintMatched.ShouldBeTrue();

            RefreshTokenFingerprint recoveredFp = CredentialFiles.Pair("refresh-c").Fingerprint;
            await CredentialFiles.WriteAsync(live, "refresh-c", Token);
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(new { oauthAccount = AppFactory.AccountJson(Outgoing) }), Token);
            await liveOwner.WriteAsync(
                CredentialFiles.Pair("refresh-a").Fingerprint,
                new AccountEmail(Outgoing),
                OAuthAccountBlock.FromJson(AppFactory.AccountJson(Outgoing)),
                Token);
            PeerV2PendingPatchStore pendingStore = new(appData);
            await pendingStore.WriteAsync(
                new PeerV2PendingPatch(
                    new AccountEmail("c@example.com"),
                    RemoteLocalSide,
                    recoveredFp,
                    AppFactory.AccountJson("c@example.com"),
                    new AccountEmail(Outgoing))
                {
                    Caller = _desktopMachine,
                },
                Token);

            await using PeerV2ImportHandler restarted = new(
                laptopCrypto,
                new PeerV2ImportStorage(options, new ClaudeStateFile(statePath), gate, localPeers),
                config,
                clock);

            Result<PeerV2Protocol.PeerV2ImportStatusView, string> recovered =
                await restarted.StatusAsync(_desktopMachine, new AccountEmail("c@example.com"), RemoteLocalSide, Token);
            recovered.IsSuccess.ShouldBeTrue(recovered.IsFailure ? recovered.Error : null);
            recovered.Value.Imported.ShouldBeTrue();

            LiveOwner? afterRecovery = await liveOwner.ResolveAsync(recoveredFp, OAuthAccountBlock.FromJson(AppFactory.AccountJson("c@example.com")), Token);
            afterRecovery.ShouldNotBeNull();
            afterRecovery.Email.Value.ShouldBe("c@example.com");
            afterRecovery.FingerprintMatched.ShouldBeTrue();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task UnknownTargetSideIsRejectedWithoutModifyingLocalCredentials()
    {
        string root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        try
        {
            string live = Path.Combine(root, "live");
            string profiles = Path.Combine(root, "profiles");
            string appData = Path.Combine(root, "appdata");
            string statePath = Path.Combine(root, ".claude.json");
            Directory.CreateDirectory(live);
            Directory.CreateDirectory(profiles);
            Directory.CreateDirectory(appData);
            await CredentialFiles.WriteAsync(live, "refresh-a", Token);
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(new { oauthAccount = AppFactory.AccountJson(Outgoing) }), Token);

            using var desktopKeys = PeerKeyMaterial.Generate();
            using var laptopKeys = PeerKeyMaterial.Generate();
            EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_laptopMachine] = laptopKeys.PublicBundle });
            EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });
            using CredentialMutationGate gate = new();
            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 5, 30, 0, TimeSpan.Zero));
            SwitchOptions options = new(live, statePath, profiles, appData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
            ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(root, appData, live);
            using PeerRegistry localPeers = new([]);

            await using PeerV2ImportHandler handler = new(
                laptopCrypto,
                new PeerV2ImportStorage(options, new ClaudeStateFile(statePath), gate, localPeers),
                config,
                clock);

            byte[] incomingBytes = Encoding.UTF8.GetBytes(CredentialFiles.Shape("refresh-b").ToJsonString());
            RefreshTokenFingerprint incomingFp = CredentialFiles.Pair("refresh-b").Fingerprint;
            byte[] aad = PeerV2Protocol.ImportAad(Incoming, SideName.Wsl.Value, incomingFp.Sha256Hex);
            PeerV2Protocol.PeerV2ImportRequestBody importBody = new()
            {
                Email = Incoming,
                TargetSide = SideName.Wsl.Value,
                Fingerprint = incomingFp.Sha256Hex,
                Account = AppFactory.AccountJson(Incoming),
                SealedCredentials = PeerV2Protocol.ToWire(desktopCrypto.Seal(incomingBytes, _laptopMachine, aad).Value),
            };

            Result<PeerV2Protocol.PeerV2ImportAnswerView, string> rejected = await handler.ImportAsync(_desktopMachine, importBody, Token);
            rejected.IsFailure.ShouldBeTrue();
            rejected.Error.ShouldContain("unknown target side");
            handler.HasPendingWork.ShouldBeFalse();
            File.Exists(Path.Combine(live, StagedImportCredentialPairStore.StagingFileName)).ShouldBeFalse();

            CredentialPair? liveStill = await StagedImportCredentialPairStore.ReadFreshAsync(
                Path.Combine(live, FileSystemCredentialPairStore.FileName), Token);
            liveStill.ShouldNotBeNull();
            liveStill.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
            (await new ClaudeStateFile(statePath).ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(Outgoing);

            Result<PeerV2Protocol.PeerV2ImportStatusView, string> statusRejected =
                await handler.StatusAsync(_desktopMachine, new AccountEmail(Incoming), SideName.Wsl, Token);
            statusRejected.IsFailure.ShouldBeTrue();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DelayedAbortForEarlierImportDoesNotCancelUnrelatedActiveImport()
    {
        string root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        try
        {
            string live = Path.Combine(root, "live");
            string profiles = Path.Combine(root, "profiles");
            string appData = Path.Combine(root, "appdata");
            string statePath = Path.Combine(root, ".claude.json");
            Directory.CreateDirectory(live);
            Directory.CreateDirectory(profiles);
            Directory.CreateDirectory(appData);
            await CredentialFiles.WriteAsync(live, "refresh-a", Token);
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(new { oauthAccount = AppFactory.AccountJson(Outgoing) }), Token);

            using var desktopKeys = PeerKeyMaterial.Generate();
            using var laptopKeys = PeerKeyMaterial.Generate();
            EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_laptopMachine] = laptopKeys.PublicBundle });
            EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });
            using CredentialMutationGate gate = new();
            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 5, 30, 0, TimeSpan.Zero));
            SwitchOptions options = new(live, statePath, profiles, appData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
            ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(root, appData, live);
            using PeerRegistry localPeers = new([]);

            await using PeerV2ImportHandler handler = new(
                laptopCrypto,
                new PeerV2ImportStorage(options, new ClaudeStateFile(statePath), gate, localPeers),
                config,
                clock);

            byte[] incomingBytes = Encoding.UTF8.GetBytes(CredentialFiles.Shape("refresh-b").ToJsonString());
            RefreshTokenFingerprint incomingFp = CredentialFiles.Pair("refresh-b").Fingerprint;
            byte[] aad = PeerV2Protocol.ImportAad(Incoming, RemoteLocalSide.Value, incomingFp.Sha256Hex);
            PeerV2Protocol.PeerV2ImportRequestBody importBody = new()
            {
                Email = Incoming,
                TargetSide = RemoteLocalSide.Value,
                Fingerprint = incomingFp.Sha256Hex,
                Account = AppFactory.AccountJson(Incoming),
                SealedCredentials = PeerV2Protocol.ToWire(desktopCrypto.Seal(incomingBytes, _laptopMachine, aad).Value),
            };

            Result<PeerV2Protocol.PeerV2ImportAnswerView, string> started = await handler.ImportAsync(_desktopMachine, importBody, Token);
            started.IsSuccess.ShouldBeTrue(started.IsFailure ? started.Error : null);
            handler.HasPendingWork.ShouldBeTrue();

            Result<Unit, string> wrongEmailAbort = await handler.AbortAsync(
                _desktopMachine,
                new PeerV2Protocol.PeerV2CommitBody { Email = Outgoing, TargetSide = RemoteLocalSide.Value },
                Token);
            wrongEmailAbort.IsFailure.ShouldBeTrue();
            handler.HasPendingWork.ShouldBeTrue();

            Result<Unit, string> wrongSideAbort = await handler.AbortAsync(
                _desktopMachine,
                new PeerV2Protocol.PeerV2CommitBody { Email = Incoming, TargetSide = SideName.Wsl.Value },
                Token);
            wrongSideAbort.IsFailure.ShouldBeTrue();
            handler.HasPendingWork.ShouldBeTrue();

            Result<PeerV2Protocol.PeerV2CommitResultView, string> committed = await handler.CommitAsync(
                _desktopMachine,
                new PeerV2Protocol.PeerV2CommitBody { Email = Incoming, TargetSide = RemoteLocalSide.Value },
                Token);
            committed.IsSuccess.ShouldBeTrue(committed.IsFailure ? committed.Error : null);

            CredentialPair? liveNow = await StagedImportCredentialPairStore.ReadFreshAsync(
                Path.Combine(live, FileSystemCredentialPairStore.FileName), Token);
            liveNow.ShouldNotBeNull();
            liveNow.Fingerprint.ShouldBe(incomingFp);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PostSwapRecoveryPatchesForwardOnlyWhenSwappedOrLiveMatchesIncoming(bool markerSwapped)
    {
        string root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        try
        {
            string live = Path.Combine(root, "live");
            string profiles = Path.Combine(root, "profiles");
            string appData = Path.Combine(root, "appdata");
            string statePath = Path.Combine(root, ".claude.json");
            Directory.CreateDirectory(live);
            Directory.CreateDirectory(profiles);
            Directory.CreateDirectory(appData);

            await CredentialFiles.WriteAsync(live, "refresh-rotated-by-cli", Token);
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(new { oauthAccount = AppFactory.AccountJson(Outgoing) }), Token);
            string stagingPath = Path.Combine(live, StagedImportCredentialPairStore.StagingFileName);
            await File.WriteAllTextAsync(stagingPath, CredentialFiles.Shape("refresh-b").ToJsonString(), Token);

            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 5, 50, 0, TimeSpan.Zero));
            LiveOwnerRecord liveOwner = new(appData, clock, NullLogger.Instance);
            await liveOwner.WriteAsync(
                CredentialFiles.Pair("refresh-a").Fingerprint,
                new AccountEmail(Outgoing),
                OAuthAccountBlock.FromJson(AppFactory.AccountJson(Outgoing)),
                Token);

            PeerV2PendingPatchStore store = new(appData);
            await store.WriteAsync(
                new PeerV2PendingPatch(
                    new AccountEmail(Incoming),
                    RemoteLocalSide,
                    CredentialFiles.Pair("refresh-b").Fingerprint,
                    AppFactory.AccountJson(Incoming),
                    new AccountEmail(Outgoing))
                {
                    Caller = _desktopMachine,
                    OutgoingFingerprint = CredentialFiles.Pair("refresh-a").Fingerprint,
                    OutgoingAccount = AppFactory.AccountJson(Outgoing),
                    Swapped = markerSwapped,
                },
                Token);

            using var desktopKeys = PeerKeyMaterial.Generate();
            using var laptopKeys = PeerKeyMaterial.Generate();
            EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });
            using CredentialMutationGate gate = new();
            SwitchOptions options = new(live, statePath, profiles, appData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
            ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(root, appData, live);
            using PeerRegistry localPeers = new([]);

            await using PeerV2ImportHandler handler = new(
                laptopCrypto,
                new PeerV2ImportStorage(options, new ClaudeStateFile(statePath), gate, localPeers),
                config,
                clock);

            Result<PeerV2Protocol.PeerV2ImportStatusView, string> status =
                await handler.StatusAsync(_desktopMachine, new AccountEmail(Incoming), RemoteLocalSide, Token);
            status.IsSuccess.ShouldBeTrue(status.IsFailure ? status.Error : null);
            store.Exists.ShouldBeFalse();
            if (markerSwapped)
            {
                status.Value.Imported.ShouldBeTrue();
                (await new ClaudeStateFile(statePath).ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(Incoming);
                RefreshTokenFingerprint rotatedFp = CredentialFiles.Pair("refresh-rotated-by-cli").Fingerprint;
                LiveOwner? owner = await liveOwner.ResolveAsync(rotatedFp, OAuthAccountBlock.FromJson(AppFactory.AccountJson(Incoming)), Token);
                owner.ShouldNotBeNull();
                owner.Email.Value.ShouldBe(Incoming);
                owner.FingerprintMatched.ShouldBeTrue();
            }
            else
            {
                status.Value.Imported.ShouldBeFalse();
                File.Exists(stagingPath).ShouldBeFalse();
                (await new ClaudeStateFile(statePath).ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(Outgoing);
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AbandonedRelayStagingFilesAreIgnoredByWslSwitchAndDiscardedOnRecovery()
    {
        await using FollowerAppFactory wsl = new();
        await wsl.Roots.WriteLiveAsync(Outgoing, "refresh-wsl-a", Token);

        SideEndpointTests.PeerLink wslLink = new();
        await using AppFactory host = new(sharedStore: true, profilesRoot: wsl.Roots.Store, peerStorePath: wsl.Roots.Store);
        HttpClient toWsl = wsl.CreateDefaultClient(wslLink);
        host.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(new PeerRegistry([new Peer(new HttpPeerRotationInstance(SideName.Wsl, toWsl), null, wsl.Roots.Store)])));
        };

        string mailbox = FileSystemCredentialPairStore.MailboxPath(wsl.Roots.Store, SideName.Wsl);
        Directory.CreateDirectory(mailbox);
        string relayClaim = Path.Combine(mailbox, PeerV2ImportHandler.RelayFilePrefix + "abandoned.claim");
        string relayExport = Path.Combine(mailbox, PeerV2ImportHandler.RelayFilePrefix + "abandoned.export");
        await File.WriteAllTextAsync(relayClaim, CredentialFiles.Shape("refresh-b").ToJsonString(), Token);
        await File.WriteAllTextAsync(relayExport, CredentialFiles.Shape("refresh-wsl-a").ToJsonString(), Token);

        WslSwitch wslSwitch = host.Services.GetRequiredService<WslSwitch>();
        WslReconciliation wslPass = await wslSwitch.ReconcileAsync(Token);

        wslPass.Banner.ShouldBeNull();
        File.Exists(Path.Combine(wsl.Roots.Store, Incoming, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();
        File.Exists(Path.Combine(wsl.Roots.Store, Outgoing, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();

        PeerV2ImportHandler importHandler = host.Services.GetRequiredService<PeerV2ImportHandler>();
        importHandler.DiscardOrphanedRelayFiles();

        File.Exists(relayClaim).ShouldBeFalse();
        File.Exists(relayExport).ShouldBeFalse();
    }

    [Fact]
    public async Task LiveDirectorySwitchRefusesFailClosedWhilePeerV2PendingPatchIsUnresolved()
    {
        await using AppFactory factory = new();
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-b", Token);
        await factory.WriteStateFileAsync(Outgoing, Token);
        await factory.ParkedProfileAsync("c@example.com", "refresh-c", Token);

        LiveDirectorySwitch localSwitch = factory.Services.GetRequiredService<LiveDirectorySwitch>();
        PeerV2PendingPatchStore store = new(factory.AppData);
        await store.WriteAsync(
            new PeerV2PendingPatch(
                new AccountEmail(Incoming),
                RemoteLocalSide,
                CredentialFiles.Pair("refresh-b").Fingerprint,
                AppFactory.AccountJson(Incoming),
                new AccountEmail(Outgoing))
            {
                Caller = _desktopMachine,
                OutgoingFingerprint = CredentialFiles.Pair("refresh-a").Fingerprint,
                Swapped = true,
            },
            Token);

        Result<SwitchOutcome, SwitchRefusal> refused = await localSwitch.SwitchToAsync(new AccountEmail("c@example.com"), Token);

        refused.IsFailure.ShouldBeTrue();
        refused.Error.ShouldBe(SwitchRefusal.LiveIdentityUnverified);
        CredentialPair? liveStill = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(factory.LiveDirectory, FileSystemCredentialPairStore.FileName), Token);
        liveStill.ShouldNotBeNull();
        liveStill.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
    }

    [Fact]
    public async Task PeerImportRefusesWhileLocalSwitchJournalIsOpen()
    {
        string root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        try
        {
            string live = Path.Combine(root, "live");
            string profiles = Path.Combine(root, "profiles");
            string appData = Path.Combine(root, "appdata");
            string statePath = Path.Combine(root, ".claude.json");
            Directory.CreateDirectory(live);
            Directory.CreateDirectory(profiles);
            Directory.CreateDirectory(appData);
            await CredentialFiles.WriteAsync(live, "refresh-a", Token);
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(new { oauthAccount = AppFactory.AccountJson(Outgoing) }), Token);

            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 6, 20, 0, TimeSpan.Zero));
            SwitchJournal localJournal = new(appData);
            await localJournal.WriteAsync(
                new SwitchJournalEntry(
                    new AccountEmail(Outgoing),
                    CredentialFiles.Pair("refresh-a").Fingerprint,
                    Path.Combine(profiles, Outgoing),
                    new AccountEmail(Incoming),
                    CredentialFiles.Pair("refresh-b").Fingerprint,
                    Path.Combine(profiles, Incoming),
                    SwitchStep.Planned,
                    clock.GetUtcNow()),
                Token);

            using var desktopKeys = PeerKeyMaterial.Generate();
            using var laptopKeys = PeerKeyMaterial.Generate();
            EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_laptopMachine] = laptopKeys.PublicBundle });
            EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });
            using CredentialMutationGate gate = new();
            SwitchOptions options = new(live, statePath, profiles, appData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
            ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(root, appData, live);
            using PeerRegistry localPeers = new([]);

            await using PeerV2ImportHandler handler = new(
                laptopCrypto,
                new PeerV2ImportStorage(options, new ClaudeStateFile(statePath), gate, localPeers),
                config,
                clock);

            byte[] incomingBytes = Encoding.UTF8.GetBytes(CredentialFiles.Shape("refresh-b").ToJsonString());
            RefreshTokenFingerprint incomingFp = CredentialFiles.Pair("refresh-b").Fingerprint;
            byte[] aad = PeerV2Protocol.ImportAad(Incoming, RemoteLocalSide.Value, incomingFp.Sha256Hex);
            PeerV2Protocol.PeerV2ImportRequestBody importBody = new()
            {
                Email = Incoming,
                TargetSide = RemoteLocalSide.Value,
                Fingerprint = incomingFp.Sha256Hex,
                Account = AppFactory.AccountJson(Incoming),
                SealedCredentials = PeerV2Protocol.ToWire(desktopCrypto.Seal(incomingBytes, _laptopMachine, aad).Value),
            };

            Result<PeerV2Protocol.PeerV2ImportAnswerView, string> refused = await handler.ImportAsync(_desktopMachine, importBody, Token);

            refused.IsFailure.ShouldBeTrue();
            refused.Error.ShouldContain("switch journal");
            handler.HasPendingWork.ShouldBeFalse();
            File.Exists(Path.Combine(live, StagedImportCredentialPairStore.StagingFileName)).ShouldBeFalse();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PeerImportUsesRecordedLiveOwnerRatherThanStaleStateFileBlockForOutgoingExport()
    {
        string root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        try
        {
            string live = Path.Combine(root, "live");
            string profiles = Path.Combine(root, "profiles");
            string appData = Path.Combine(root, "appdata");
            string statePath = Path.Combine(root, ".claude.json");
            Directory.CreateDirectory(live);
            Directory.CreateDirectory(profiles);
            Directory.CreateDirectory(appData);

            const string realLiveEmail = "real@example.com";
            await CredentialFiles.WriteAsync(live, "refresh-real", Token);
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(new { oauthAccount = AppFactory.AccountJson(Outgoing) }), Token);

            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 6, 20, 0, TimeSpan.Zero));
            LiveOwnerRecord liveOwner = new(appData, clock, NullLogger.Instance);
            System.Text.Json.Nodes.JsonObject realBlock = AppFactory.AccountJson(realLiveEmail);
            await liveOwner.WriteAsync(
                CredentialFiles.Pair("refresh-real").Fingerprint,
                new AccountEmail(realLiveEmail),
                OAuthAccountBlock.FromJson(realBlock),
                Token);

            using var desktopKeys = PeerKeyMaterial.Generate();
            using var laptopKeys = PeerKeyMaterial.Generate();
            EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_laptopMachine] = laptopKeys.PublicBundle });
            EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });
            using CredentialMutationGate gate = new();
            SwitchOptions options = new(live, statePath, profiles, appData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
            ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(root, appData, live);
            using PeerRegistry localPeers = new([]);

            await using PeerV2ImportHandler handler = new(
                laptopCrypto,
                new PeerV2ImportStorage(options, new ClaudeStateFile(statePath), gate, localPeers),
                config,
                clock);

            byte[] incomingBytes = Encoding.UTF8.GetBytes(CredentialFiles.Shape("refresh-b").ToJsonString());
            RefreshTokenFingerprint incomingFp = CredentialFiles.Pair("refresh-b").Fingerprint;
            byte[] aad = PeerV2Protocol.ImportAad(Incoming, RemoteLocalSide.Value, incomingFp.Sha256Hex);
            PeerV2Protocol.PeerV2ImportRequestBody importBody = new()
            {
                Email = Incoming,
                TargetSide = RemoteLocalSide.Value,
                Fingerprint = incomingFp.Sha256Hex,
                Account = AppFactory.AccountJson(Incoming),
                SealedCredentials = PeerV2Protocol.ToWire(desktopCrypto.Seal(incomingBytes, _laptopMachine, aad).Value),
            };

            Result<PeerV2Protocol.PeerV2ImportAnswerView, string> answer = await handler.ImportAsync(_desktopMachine, importBody, Token);

            answer.IsSuccess.ShouldBeTrue(answer.IsFailure ? answer.Error : null);
            answer.Value.Outgoing.ShouldBe(realLiveEmail);
            answer.Value.OutgoingAccount!["emailAddress"]!.GetValue<string>().ShouldBe(realLiveEmail);

            byte[] expectedExportAad = PeerV2Protocol.ExportAad(
                realLiveEmail,
                RemoteLocalSide.Value,
                CredentialFiles.Pair("refresh-real").Fingerprint.Sha256Hex);
            Result<ReadOnlyMemory<byte>, string> unsealed = desktopCrypto.Unseal(
                PeerV2Protocol.FromWire(answer.Value.SealedExport).Value,
                _laptopMachine,
                expectedExportAad);
            unsealed.IsSuccess.ShouldBeTrue(unsealed.IsFailure ? unsealed.Error : null);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private sealed class TimerClock(DateTimeOffset start) : TimeProvider
    {
        private readonly Lock _mutex = new();
        private readonly List<ScheduledTimer> _timers = [];
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_mutex)
            {
                return _now;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ScheduledTimer timer = new(this, callback, state);
            lock (_mutex)
            {
                _timers.Add(timer);
            }

            _ = timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan amount)
        {
            List<ScheduledTimer> ready = [];
            lock (_mutex)
            {
                _now += amount;
                foreach (ScheduledTimer timer in _timers)
                {
                    if (!timer.Disposed && timer.DueAt is DateTimeOffset dueAt && _now >= dueAt)
                    {
                        timer.DueAt = null;
                        ready.Add(timer);
                    }
                }
            }

            foreach (ScheduledTimer timer in ready)
            {
                timer.Invoke();
            }
        }

        private sealed class ScheduledTimer(TimerClock owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? DueAt { get; set; }

            public bool Disposed { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                _ = period;
                lock (owner._mutex)
                {
                    if (Disposed)
                    {
                        return false;
                    }

                    DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                    return true;
                }
            }

            public void Invoke() => callback(state);

            public void Dispose()
            {
                lock (owner._mutex)
                {
                    Disposed = true;
                    DueAt = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
