using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Endpoints;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

public sealed class RemotePeerSwitchRecoveryTests
{
    private const string Outgoing = "a@example.com";
    private const string ActualOutgoing = "real@example.com";
    private const string Incoming = "b@example.com";
    private static readonly MachineId _desktopMachine = MachineId.Parse("desktop-01").Value;
    private static readonly MachineId _laptopMachine = MachineId.Parse("laptop-01").Value;

    private static SideName RemoteLocalSide => PeerV2ImportHandler.LocalSideName;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OrphanedRemoteExportWhoseAccountIsStillLiveOnRemoteIsDiscardedNotParked()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateRemoteNode(laptopKeys, desktopKeys);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        string root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using RemoteCoordinatorFixture desktop = new(root, desktopKeys, laptopKeys, laptop);
            TargetId target = new(_laptopMachine, RemoteLocalSide);
            string outgoingFolder = desktop.Profiles.FolderPathFor(new AccountEmail(Outgoing));
            Directory.CreateDirectory(desktop.Coordinator.RemoteMailboxPath(target));
            string exportPath = desktop.Coordinator.RemoteExportPath(target, outgoingFolder);
            await File.WriteAllTextAsync(exportPath, CredentialFiles.Shape("refresh-a").ToJsonString(), Token);

            RemoteSwitchReconciliation reconciled = await desktop.Coordinator.ReconcileAsync(Token);

            reconciled.Resolved.ShouldBeTrue(reconciled.Outcome);
            File.Exists(exportPath).ShouldBeFalse();
            File.Exists(Path.Combine(outgoingFolder, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();
            Directory.Exists(desktop.Coordinator.RemoteMailboxPath(target)).ShouldBeFalse();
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
    public async Task VerifyAndWriteExportUpdatesJournalWithActualOutgoingEmailBeforeWritingExport()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateRemoteNode(laptopKeys, desktopKeys);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-real", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);
        await new LiveOwnerRecord(laptop.AppData, laptop.Clock, NullLogger.Instance).WriteAsync(
            CredentialFiles.Pair("refresh-real").Fingerprint,
            new AccountEmail(ActualOutgoing),
            OAuthAccountBlock.FromJson(AppFactory.AccountJson(ActualOutgoing)),
            Token);

        string root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        try
        {
            bool dropCommit = true;
            using RemoteCoordinatorFixture desktop = new(
                root,
                desktopKeys,
                laptopKeys,
                laptop,
                dropOperation: op =>
                {
                    if (op == "POST /api/peer/v2/import/commit" && dropCommit)
                    {
                        dropCommit = false;
                        return true;
                    }

                    return false;
                });

            string incomingFolder = desktop.Profiles.FolderPathFor(new AccountEmail(Incoming));
            Directory.CreateDirectory(incomingFolder);
            await File.WriteAllTextAsync(
                Path.Combine(incomingFolder, FileSystemCredentialPairStore.FileName),
                CredentialFiles.Shape("refresh-b").ToJsonString(),
                Token);
            await File.WriteAllTextAsync(
                Path.Combine(incomingFolder, ProfileFolderStore.ProfileFileName),
                AppFactory.AccountJson(Incoming).ToJsonString(),
                Token);

            TargetId target = new(_laptopMachine, RemoteLocalSide);
            Result<RemoteSwitchOutcome, SwitchRefusal> stalled =
                await desktop.Coordinator.SwitchToAsync(target, new AccountEmail(Incoming), Token);

            stalled.IsFailure.ShouldBeTrue();
            stalled.Error.ShouldBe(SwitchRefusal.SideOffline);

            RemoteSwitchJournalEntry? openJournal = await desktop.Journal.ReadOpenAsync(Token);
            openJournal.ShouldNotBeNull();
            openJournal.Outgoing.ShouldNotBeNull();
            openJournal.Outgoing.Email.Value.ShouldBe(ActualOutgoing);
            File.Exists(desktop.Coordinator.RemoteExportPath(target, desktop.Profiles.FolderPathFor(new AccountEmail(ActualOutgoing)))).ShouldBeTrue();
            File.Exists(desktop.Coordinator.RemoteExportPath(target, desktop.Profiles.FolderPathFor(new AccountEmail(Outgoing)))).ShouldBeFalse();

            RemoteSwitchReconciliation reconciled = await desktop.Coordinator.ReconcileAsync(Token);
            reconciled.Resolved.ShouldBeTrue(reconciled.Outcome);
            CredentialPair? parkedActual = await desktop.Pairs.ReadParkedAsync(desktop.Profiles.FolderPathFor(new AccountEmail(ActualOutgoing)), Token);
            parkedActual.ShouldNotBeNull();
            parkedActual.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-real").Fingerprint);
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
    public async Task QuotaRefreshSkipsRemoteWslHolderAndNeverDropsItsHolderRecord()
    {
        await using FollowerAppFactory localWsl = new();
        await localWsl.Roots.WriteLiveAsync(Outgoing, "refresh-wsl-local", Token);

        SideEndpointTests.PeerLink wslLink = new();
        await using AppFactory desktop = new(sharedStore: true, profilesRoot: localWsl.Roots.Store, peerStorePath: localWsl.Roots.Store);
        HttpClient toWsl = localWsl.CreateDefaultClient(wslLink);
        desktop.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(new PeerRegistry([new Peer(new HttpPeerRotationInstance(SideName.Wsl, toWsl), null, localWsl.Roots.Store)])));
            services.Replace(ServiceDescriptor.Singleton(provider => new SharedStoreSlots(
                desktop.ProfilesRoot,
                enabled: true,
                provider.GetRequiredService<CredentialMutationGate>(),
                provider.GetRequiredService<ILoginSessionRunner>(),
                NullLogger<SharedStoreSlots>.Instance)
            {
                LocalMachine = _desktopMachine,
            }));
        };

        AccountEmail remoteAccount = new("remote-wsl@example.com");
        string remoteFolder = Path.Combine(desktop.ProfilesRoot, ProfileFolderName.FromEmail(remoteAccount));
        Directory.CreateDirectory(remoteFolder);
        await File.WriteAllTextAsync(
            Path.Combine(remoteFolder, ProfileFolderStore.ProfileFileName),
            AppFactory.AccountJson(remoteAccount.Value).ToJsonString(),
            Token);
        await HolderRecordFile.WriteAsync(
            remoteFolder,
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-remote-wsl").Fingerprint, desktop.Clock.GetUtcNow(), _laptopMachine),
            Token);

        QuotaRefresh refresh = desktop.Services.GetRequiredService<QuotaRefresh>();
        await refresh.RunAsync(RefreshRequest.All, Token);

        HolderRecord? stillPresent = await HolderRecordFile.ReadAsync(remoteFolder, Token);
        stillPresent.ShouldNotBeNull();
        stillPresent.Machine.ShouldBe(_laptopMachine);
        stillPresent.Side.ShouldBe(SideName.Wsl);

        RefreshOutcome? outcome = desktop.Services.GetRequiredService<QuotaState>().OutcomeFor(remoteAccount);
        outcome.ShouldNotBeNull();
        outcome.Kind.ShouldBe(RefreshOutcomeKind.HeldElsewhere);
    }

    [Fact]
    public async Task ChildRelayPreservesAuthoritativeOutgoingAccountBlockWhenChildDashboardIsStale()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using FollowerAppFactory laptopWsl = new();
        await laptopWsl.Roots.WriteLiveAsync(Outgoing, "refresh-real", Token);
        await new LiveOwnerRecord(laptopWsl.Roots.AppData, laptopWsl.Roots.Clock, NullLogger.Instance).WriteAsync(
            CredentialFiles.Pair("refresh-real").Fingerprint,
            new AccountEmail(ActualOutgoing),
            OAuthAccountBlock.FromJson(AppFactory.AccountJson(ActualOutgoing)),
            Token);

        SideEndpointTests.PeerLink wslLink = new();
        await using AppFactory laptop = new(sharedStore: true, profilesRoot: laptopWsl.Roots.Store, peerStorePath: laptopWsl.Roots.Store);
        laptop.ConfigureMachine(_laptopMachine, "Laptop", MachineRole.Edge);
        HttpClient toWsl = laptopWsl.CreateDefaultClient(wslLink);
        RemotePeerConfiguration desktopPeer = new(
            _desktopMachine,
            "Desktop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://desktop.local/"), desktopKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.SingleSlotLeased, [SideName.Windows, SideName.Wsl, RemoteLocalSide], RemotePeerPolicy.DefaultCommitBudget));
        laptop.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(laptopKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([desktopPeer])));
            services.Replace(ServiceDescriptor.Singleton(new PeerRegistry([new Peer(new HttpPeerRotationInstance(SideName.Wsl, toWsl), null, laptopWsl.Roots.Store)])));
        };

        string root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using RemoteCoordinatorFixture desktop = new(root, desktopKeys, laptopKeys, laptop);
            string incomingFolder = desktop.Profiles.FolderPathFor(new AccountEmail(Incoming));
            Directory.CreateDirectory(incomingFolder);
            await File.WriteAllTextAsync(
                Path.Combine(incomingFolder, FileSystemCredentialPairStore.FileName),
                CredentialFiles.Shape("refresh-b").ToJsonString(),
                Token);
            await File.WriteAllTextAsync(
                Path.Combine(incomingFolder, ProfileFolderStore.ProfileFileName),
                AppFactory.AccountJson(Incoming).ToJsonString(),
                Token);

            Result<RemoteSwitchOutcome, SwitchRefusal> outcome =
                await desktop.Coordinator.SwitchToAsync(new TargetId(_laptopMachine, SideName.Wsl), new AccountEmail(Incoming), Token);

            outcome.IsSuccess.ShouldBeTrue(outcome.IsFailure ? outcome.Error.ToString() : null);
            outcome.Value.ParkedAs?.Value.ShouldBe(ActualOutgoing);

            string actualFolder = desktop.Profiles.FolderPathFor(new AccountEmail(ActualOutgoing));
            OAuthAccountBlock? parkedProfile = await desktop.Profiles.ReadAccountAsync(actualFolder, Token);
            parkedProfile.ShouldNotBeNull();
            parkedProfile.Email.ShouldBe(new AccountEmail(ActualOutgoing));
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
    public async Task PeerImportRejectsMissingMalformedAndMismatchedAccountBlocksBeforeStaging()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateRemoteNode(laptopKeys, desktopKeys);
        using HttpClient http = laptop.CreateAnonymousClient();
        RemotePeerConfiguration laptopPeer = new(
            _laptopMachine,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, http.BaseAddress!, laptopKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [RemoteLocalSide], RemotePeerPolicy.DefaultCommitBudget));
        RemotePeerRegistry registry = new([laptopPeer]);
        EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, registry.PinnedBundles());
        DirectMeshHttpsTransport transport = new(desktopCrypto, http, registry, laptop.Clock);

        byte[] incomingBytes = System.Text.Encoding.UTF8.GetBytes(CredentialFiles.Shape("refresh-b").ToJsonString());
        RefreshTokenFingerprint incomingFp = CredentialFiles.Pair("refresh-b").Fingerprint;
        byte[] aad = PeerV2Protocol.ImportAad(Incoming, RemoteLocalSide.Value, incomingFp.Sha256Hex);
        PeerV2Protocol.SealedPayloadWire sealedCreds = PeerV2Protocol.ToWire(desktopCrypto.Seal(incomingBytes, _laptopMachine, aad).Value);

        JsonObject?[] badAccounts =
        [
            null,
            new JsonObject { ["emailAddress"] = 42 },
            AppFactory.AccountJson("other@example.com"),
        ];

        TargetId target = new(_laptopMachine, RemoteLocalSide);
        foreach (JsonObject? badAccount in badAccounts)
        {
            PeerV2Protocol.PeerV2ImportRequestBody body = new()
            {
                Email = Incoming,
                TargetSide = RemoteLocalSide.Value,
                Fingerprint = incomingFp.Sha256Hex,
                Account = badAccount,
                SealedCredentials = sealedCreds,
            };
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(body, PeerV2Protocol.JsonOptions);
            Result<PeerTransportResponse, string> response = await transport.SendAsync(
                new PeerTransportRequest(target, "POST /api/peer/v2/import", payload, laptop.Clock.GetUtcNow()),
                Token);

            response.IsSuccess.ShouldBeTrue(response.IsFailure ? response.Error : null);
            response.Value.StatusCode.ShouldBe(400);
        }

        File.Exists(Path.Combine(laptop.LiveDirectory, StagedImportCredentialPairStore.StagingFileName)).ShouldBeFalse();
        laptop.Services.GetRequiredService<PeerV2ImportHandler>().HasPendingWork.ShouldBeFalse();
    }

    [Fact]
    public async Task StatusAsyncRejectsStaleStateFileWhenLiveOwnerDisagreesOrCredentialsAreAbsent()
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

            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 7, 0, 0, TimeSpan.Zero));
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(new { oauthAccount = AppFactory.AccountJson(Incoming) }), Token);

            using var desktopKeys = PeerKeyMaterial.Generate();
            using var laptopKeys = PeerKeyMaterial.Generate();
            EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });
            using CredentialMutationGate gate = new();
            SwitchOptions options = new(live, statePath, profiles, appData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
            Core.Configuration.ClaudeCodeAccountRotationConfiguration config = App.Configuration.ConfigurationDefaults.ForUser(root, appData, live);
            using PeerRegistry localPeers = new([]);

            await using PeerV2ImportHandler handler = new(
                laptopCrypto,
                new PeerV2ImportStorage(options, new ClaudeStateFile(statePath), gate, localPeers),
                config,
                clock);

            Result<PeerV2Protocol.PeerV2ImportStatusView, string> withoutLiveCreds =
                await handler.StatusAsync(_desktopMachine, new AccountEmail(Incoming), RemoteLocalSide, Token);
            withoutLiveCreds.IsSuccess.ShouldBeTrue();
            withoutLiveCreds.Value.Imported.ShouldBeFalse();

            await CredentialFiles.WriteAsync(live, "refresh-real", Token);
            await new LiveOwnerRecord(appData, clock, NullLogger.Instance).WriteAsync(
                CredentialFiles.Pair("refresh-real").Fingerprint,
                new AccountEmail(ActualOutgoing),
                OAuthAccountBlock.FromJson(AppFactory.AccountJson(ActualOutgoing)),
                Token);

            Result<PeerV2Protocol.PeerV2ImportStatusView, string> staleStateBlock =
                await handler.StatusAsync(_desktopMachine, new AccountEmail(Incoming), RemoteLocalSide, Token);
            staleStateBlock.IsSuccess.ShouldBeTrue();
            staleStateBlock.Value.Imported.ShouldBeFalse();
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
    public async Task SupersededExportReturnedWhileReplacementIsLiveOnCoordinatorIsQuarantinedNotParked()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateRemoteNode(laptopKeys, desktopKeys);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a-superseded", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        string root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using RemoteCoordinatorFixture desktop = new(root, desktopKeys, laptopKeys, laptop);
            await CredentialFiles.WriteAsync(Path.Combine(root, "live"), "refresh-a-live-replacement", Token);
            await File.WriteAllTextAsync(
                Path.Combine(root, ".claude.json"),
                JsonSerializer.Serialize(new { oauthAccount = AppFactory.AccountJson(Outgoing) }),
                Token);

            string incomingFolder = desktop.Profiles.FolderPathFor(new AccountEmail(Incoming));
            Directory.CreateDirectory(incomingFolder);
            await File.WriteAllTextAsync(
                Path.Combine(incomingFolder, FileSystemCredentialPairStore.FileName),
                CredentialFiles.Shape("refresh-b").ToJsonString(),
                Token);
            await File.WriteAllTextAsync(
                Path.Combine(incomingFolder, ProfileFolderStore.ProfileFileName),
                AppFactory.AccountJson(Incoming).ToJsonString(),
                Token);

            string outgoingFolder = desktop.Profiles.FolderPathFor(new AccountEmail(Outgoing));
            Directory.CreateDirectory(outgoingFolder);
            await SupersededFamilyFile.WriteAsync(
                outgoingFolder,
                new HolderRecord(RemoteLocalSide, CredentialFiles.Pair("refresh-a-superseded").Fingerprint, laptop.Clock.GetUtcNow(), _laptopMachine),
                Token);

            TargetId target = new(_laptopMachine, RemoteLocalSide);
            Result<RemoteSwitchOutcome, SwitchRefusal> outcome =
                await desktop.Coordinator.SwitchToAsync(target, new AccountEmail(Incoming), Token);

            outcome.IsSuccess.ShouldBeTrue(outcome.IsFailure ? outcome.Error.ToString() : null);
            File.Exists(Path.Combine(outgoingFolder, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();
            (await SupersededFamilyFile.ReadAsync(outgoingFolder, Token)).ShouldBeNull();

            string supersededFpPrefix = CredentialFiles.Pair("refresh-a-superseded").Fingerprint.Sha256Hex[..12];
            string quarantinedFile = Path.Combine(
                root,
                "appdata",
                "quarantine",
                "superseded",
                Outgoing,
                supersededFpPrefix,
                FileSystemCredentialPairStore.FileName);
            File.Exists(quarantinedFile).ShouldBeTrue();
            Directory.Exists(desktop.Coordinator.RemoteMailboxPath(target)).ShouldBeFalse();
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
    [InlineData("force-org")]
    [InlineData("unreadable")]
    public async Task PeerImportRefusesWhenManagedLoginPolicyBlocksSwitching(string mode)
    {
        string root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        try
        {
            string live = Path.Combine(root, "live");
            string profiles = Path.Combine(root, "profiles");
            string appData = Path.Combine(root, "appdata");
            string statePath = Path.Combine(root, ".claude.json");
            string managedPath = Path.Combine(root, "managed-settings.json");
            Directory.CreateDirectory(live);
            Directory.CreateDirectory(profiles);
            Directory.CreateDirectory(appData);
            await CredentialFiles.WriteAsync(live, "refresh-a", Token);
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(new { oauthAccount = AppFactory.AccountJson(Outgoing) }), Token);
            await File.WriteAllTextAsync(
                managedPath,
                mode == "force-org" ? JsonSerializer.Serialize(new { forceLoginOrgUUID = "org-locked-123" }) : "{ invalid json",
                Token);

            ManagedLoginPolicyReader policyReader = new(
                managedPath,
                static () => Result<string?, string>.Success(null),
                static () => Result<string?, string>.Success(null));

            using var desktopKeys = PeerKeyMaterial.Generate();
            using var laptopKeys = PeerKeyMaterial.Generate();
            EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_laptopMachine] = laptopKeys.PublicBundle });
            EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });
            using CredentialMutationGate gate = new();
            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 7, 10, 0, TimeSpan.Zero));
            SwitchOptions options = new(live, statePath, profiles, appData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
            Core.Configuration.ClaudeCodeAccountRotationConfiguration config = App.Configuration.ConfigurationDefaults.ForUser(root, appData, live);
            using PeerRegistry localPeers = new([]);

            await using PeerV2ImportHandler handler = new(
                laptopCrypto,
                new PeerV2ImportStorage(options, new ClaudeStateFile(statePath), gate, localPeers) { PolicyReader = policyReader },
                config,
                clock);

            byte[] incomingBytes = System.Text.Encoding.UTF8.GetBytes(CredentialFiles.Shape("refresh-b").ToJsonString());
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
            refused.Error.ShouldContain("managed login policy");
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
    public async Task PeerImportHonorsCallerPeerConfiguredCommitBudgetInsteadOfDefault()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = new();
        laptop.ConfigureMachine(_laptopMachine, "Laptop", MachineRole.Edge);
        RemotePeerConfiguration callerPeer = new(
            _desktopMachine,
            "Desktop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://desktop.local/"), desktopKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.SingleSlotLeased, [SideName.Windows, SideName.Wsl, RemoteLocalSide], TimeSpan.FromSeconds(5)));
        laptop.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(laptopKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([callerPeer])));
        };

        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        using HttpClient http = laptop.CreateAnonymousClient();
        RemotePeerConfiguration laptopPeer = new(
            _laptopMachine,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, http.BaseAddress!, laptopKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [RemoteLocalSide], TimeSpan.FromSeconds(5)));
        RemotePeerRegistry desktopRegistry = new([laptopPeer]);
        EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, desktopRegistry.PinnedBundles());
        DirectMeshHttpsTransport transport = new(desktopCrypto, http, desktopRegistry, laptop.Clock);

        byte[] incomingBytes = System.Text.Encoding.UTF8.GetBytes(CredentialFiles.Shape("refresh-b").ToJsonString());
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

        TargetId target = new(_laptopMachine, RemoteLocalSide);
        Result<PeerTransportResponse, string> imported = await transport.SendAsync(
            new PeerTransportRequest(
                target,
                "POST /api/peer/v2/import",
                JsonSerializer.SerializeToUtf8Bytes(importBody, PeerV2Protocol.JsonOptions),
                laptop.Clock.GetUtcNow()),
            Token);
        imported.IsSuccess.ShouldBeTrue(imported.IsFailure ? imported.Error : null);
        imported.Value.StatusCode.ShouldBe(200);

        laptop.Clock.Advance(TimeSpan.FromSeconds(6));

        PeerV2Protocol.PeerV2CommitBody commitBody = new() { Email = Incoming, TargetSide = RemoteLocalSide.Value };
        Result<PeerTransportResponse, string> lateCommit = await transport.SendAsync(
            new PeerTransportRequest(
                target,
                "POST /api/peer/v2/import/commit",
                JsonSerializer.SerializeToUtf8Bytes(commitBody, PeerV2Protocol.JsonOptions),
                laptop.Clock.GetUtcNow()),
            Token);
        lateCommit.IsSuccess.ShouldBeTrue();
        lateCommit.Value.StatusCode.ShouldBe(409);
        System.Text.Encoding.UTF8.GetString(lateCommit.Value.Payload.Span).ShouldContain("commit budget elapsed");
    }

    [Fact]
    public async Task RemoteSwitchRejectsExpiredLoginBeforeClaimingSlot()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateRemoteNode(laptopKeys, desktopKeys);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        string root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using RemoteCoordinatorFixture desktop = new(root, desktopKeys, laptopKeys, laptop);
            string incomingFolder = desktop.Profiles.FolderPathFor(new AccountEmail(Incoming));
            Directory.CreateDirectory(incomingFolder);
            DateTimeOffset expiredAt = laptop.Clock.GetUtcNow().AddMinutes(-5);
            JsonObject expiredShape = CredentialFiles.Shape("refresh-expired");
            expiredShape["claudeAiOauth"]!["refreshTokenExpiresAt"] = expiredAt.ToUnixTimeMilliseconds();
            string pairPath = Path.Combine(incomingFolder, FileSystemCredentialPairStore.FileName);
            await File.WriteAllTextAsync(pairPath, expiredShape.ToJsonString(), Token);
            await File.WriteAllTextAsync(
                Path.Combine(incomingFolder, ProfileFolderStore.ProfileFileName),
                AppFactory.AccountJson(Incoming).ToJsonString(),
                Token);

            Result<RemoteSwitchOutcome, SwitchRefusal> refused =
                await desktop.Coordinator.SwitchToAsync(new TargetId(_laptopMachine, RemoteLocalSide), new AccountEmail(Incoming), Token);

            refused.IsFailure.ShouldBeTrue();
            refused.Error.ShouldBe(SwitchRefusal.TargetLoginExpired);
            (await desktop.Journal.ReadOpenAsync(Token)).ShouldBeNull();
            (await HolderRecordFile.ReadAsync(incomingFolder, Token)).ShouldBeNull();
            File.Exists(pairPath).ShouldBeTrue();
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
    public async Task RestoreActiveAfterMismatchUsesActiveCustomCommitBudgetRatherThanDefault()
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
            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 7, 20, 0, TimeSpan.Zero));
            SwitchOptions options = new(live, statePath, profiles, appData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
            Core.Configuration.ClaudeCodeAccountRotationConfiguration config = App.Configuration.ConfigurationDefaults.ForUser(root, appData, live);
            using PeerRegistry localPeers = new([]);

            await using PeerV2ImportHandler handler = new(
                laptopCrypto,
                new PeerV2ImportStorage(options, new ClaudeStateFile(statePath), gate, localPeers),
                config,
                clock);

            byte[] incomingBytes = System.Text.Encoding.UTF8.GetBytes(CredentialFiles.Shape("refresh-b").ToJsonString());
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

            (await handler.ImportAsync(_desktopMachine, importBody, Token, TimeSpan.FromSeconds(5))).IsSuccess.ShouldBeTrue();

            clock.Advance(TimeSpan.FromSeconds(4));
            Result<PeerV2Protocol.PeerV2CommitResultView, string> earlyMismatch = await handler.CommitAsync(
                _desktopMachine, new PeerV2Protocol.PeerV2CommitBody { Email = Outgoing, TargetSide = RemoteLocalSide.Value }, Token);
            earlyMismatch.IsFailure.ShouldBeTrue();
            earlyMismatch.Error.ShouldContain("does not match commit target");
            handler.HasPendingWork.ShouldBeTrue();

            clock.Advance(TimeSpan.FromSeconds(2));
            Result<PeerV2Protocol.PeerV2CommitResultView, string> lateCommit = await handler.CommitAsync(
                _desktopMachine, new PeerV2Protocol.PeerV2CommitBody { Email = Incoming, TargetSide = RemoteLocalSide.Value }, Token);
            lateCommit.IsFailure.ShouldBeTrue();
            lateCommit.Error.ShouldContain("commit budget elapsed");
            handler.HasPendingWork.ShouldBeFalse();
            (await StagedImportCredentialPairStore.ReadFreshAsync(Path.Combine(live, FileSystemCredentialPairStore.FileName), Token))!
                .Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);

            (await handler.ImportAsync(_desktopMachine, importBody, Token, TimeSpan.FromSeconds(5))).IsSuccess.ShouldBeTrue();
            clock.Advance(TimeSpan.FromSeconds(6));
            Result<PeerV2Protocol.PeerV2CommitResultView, string> lateMismatch = await handler.CommitAsync(
                _desktopMachine, new PeerV2Protocol.PeerV2CommitBody { Email = Outgoing, TargetSide = RemoteLocalSide.Value }, Token);
            lateMismatch.IsFailure.ShouldBeTrue();
            lateMismatch.Error.ShouldContain("does not match commit target");
            handler.HasPendingWork.ShouldBeFalse();
            (await StagedImportCredentialPairStore.ReadFreshAsync(Path.Combine(live, FileSystemCredentialPairStore.FileName), Token))!
                .Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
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
    public async Task ChildRelayImportCapsCustomCommitBudgetToChildFollowerBudget()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using FollowerAppFactory laptopWsl = new();
        await laptopWsl.Roots.WriteLiveAsync(Outgoing, "refresh-wsl-a", Token);

        SideEndpointTests.PeerLink wslLink = new();
        await using AppFactory laptop = new(sharedStore: true, profilesRoot: laptopWsl.Roots.Store, peerStorePath: laptopWsl.Roots.Store);
        laptop.ConfigureMachine(_laptopMachine, "Laptop", MachineRole.Edge);
        HttpClient toWsl = laptopWsl.CreateDefaultClient(wslLink);
        RemotePeerConfiguration desktopPeer = new(
            _desktopMachine,
            "Desktop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://desktop.local/"), desktopKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.SingleSlotLeased, [SideName.Windows, SideName.Wsl, RemoteLocalSide], TimeSpan.FromSeconds(120)));
        laptop.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(laptopKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([desktopPeer])));
            services.Replace(ServiceDescriptor.Singleton(new PeerRegistry([new Peer(new HttpPeerRotationInstance(SideName.Wsl, toWsl), null, laptopWsl.Roots.Store)])));
        };

        using HttpClient http = laptop.CreateAnonymousClient();
        RemotePeerConfiguration laptopPeer = new(
            _laptopMachine,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, http.BaseAddress!, laptopKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Wsl], TimeSpan.FromSeconds(120)));
        RemotePeerRegistry desktopRegistry = new([laptopPeer]);
        EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, desktopRegistry.PinnedBundles());
        DirectMeshHttpsTransport transport = new(desktopCrypto, http, desktopRegistry, laptop.Clock);

        byte[] incomingBytes = System.Text.Encoding.UTF8.GetBytes(CredentialFiles.Shape("refresh-b").ToJsonString());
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

        TargetId target = new(_laptopMachine, SideName.Wsl);
        Result<PeerTransportResponse, string> imported = await transport.SendAsync(
            new PeerTransportRequest(
                target,
                "POST /api/peer/v2/import",
                JsonSerializer.SerializeToUtf8Bytes(importBody, PeerV2Protocol.JsonOptions),
                laptop.Clock.GetUtcNow()),
            Token);
        imported.IsSuccess.ShouldBeTrue(imported.IsFailure ? imported.Error : null);
        imported.Value.StatusCode.ShouldBe(200);

        laptop.Clock.Advance(FollowerImport.DefaultCommitBudget + TimeSpan.FromSeconds(1));

        PeerV2Protocol.PeerV2CommitBody commitBody = new() { Email = Incoming, TargetSide = SideName.Wsl.Value };
        Result<PeerTransportResponse, string> lateCommit = await transport.SendAsync(
            new PeerTransportRequest(
                target,
                "POST /api/peer/v2/import/commit",
                JsonSerializer.SerializeToUtf8Bytes(commitBody, PeerV2Protocol.JsonOptions),
                laptop.Clock.GetUtcNow()),
            Token);
        lateCommit.IsSuccess.ShouldBeTrue();
        lateCommit.Value.StatusCode.ShouldBe(409);
        System.Text.Encoding.UTF8.GetString(lateCommit.Value.Payload.Span).ShouldContain("commit budget elapsed");
    }

    [Fact]
    public async Task RemoteSwitchRefusesWhileLocalSwitchJournalIsOpen()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateRemoteNode(laptopKeys, desktopKeys);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        string root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using RemoteCoordinatorFixture desktop = new(root, desktopKeys, laptopKeys, laptop);
            string incomingFolder = desktop.Profiles.FolderPathFor(new AccountEmail(Incoming));
            Directory.CreateDirectory(incomingFolder);
            await File.WriteAllTextAsync(
                Path.Combine(incomingFolder, FileSystemCredentialPairStore.FileName),
                CredentialFiles.Shape("refresh-b").ToJsonString(),
                Token);
            await File.WriteAllTextAsync(
                Path.Combine(incomingFolder, ProfileFolderStore.ProfileFileName),
                AppFactory.AccountJson(Incoming).ToJsonString(),
                Token);

            await new SwitchJournal(Path.Combine(root, "appdata")).WriteAsync(
                new SwitchJournalEntry(
                    new AccountEmail(Outgoing),
                    CredentialFiles.Pair("refresh-a").Fingerprint,
                    desktop.Profiles.FolderPathFor(new AccountEmail(Outgoing)),
                    new AccountEmail(Incoming),
                    CredentialFiles.Pair("refresh-b").Fingerprint,
                    incomingFolder,
                    SwitchStep.Planned,
                    laptop.Clock.GetUtcNow()),
                Token);

            Result<RemoteSwitchOutcome, SwitchRefusal> refused =
                await desktop.Coordinator.SwitchToAsync(new TargetId(_laptopMachine, RemoteLocalSide), new AccountEmail(Incoming), Token);

            refused.IsFailure.ShouldBeTrue();
            refused.Error.ShouldBe(SwitchRefusal.LiveIdentityUnverified);
            (await desktop.Journal.ReadOpenAsync(Token)).ShouldBeNull();
            File.Exists(Path.Combine(incomingFolder, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();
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
    public async Task StaleSupersededRecordFromAbortedLoginIsDroppedAndReturningExportParksNormally()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateRemoteNode(laptopKeys, desktopKeys);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a-only-copy", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        string root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using RemoteCoordinatorFixture desktop = new(root, desktopKeys, laptopKeys, laptop);
            string incomingFolder = desktop.Profiles.FolderPathFor(new AccountEmail(Incoming));
            Directory.CreateDirectory(incomingFolder);
            await File.WriteAllTextAsync(Path.Combine(incomingFolder, FileSystemCredentialPairStore.FileName), CredentialFiles.Shape("refresh-b").ToJsonString(), Token);
            await File.WriteAllTextAsync(Path.Combine(incomingFolder, ProfileFolderStore.ProfileFileName), AppFactory.AccountJson(Incoming).ToJsonString(), Token);

            string outgoingFolder = desktop.Profiles.FolderPathFor(new AccountEmail(Outgoing));
            Directory.CreateDirectory(outgoingFolder);
            await SupersededFamilyFile.WriteAsync(
                outgoingFolder,
                new HolderRecord(RemoteLocalSide, CredentialFiles.Pair("refresh-a-only-copy").Fingerprint, laptop.Clock.GetUtcNow(), _laptopMachine),
                Token);

            Result<RemoteSwitchOutcome, SwitchRefusal> outcome =
                await desktop.Coordinator.SwitchToAsync(new TargetId(_laptopMachine, RemoteLocalSide), new AccountEmail(Incoming), Token);

            outcome.IsSuccess.ShouldBeTrue(outcome.IsFailure ? outcome.Error.ToString() : null);
            (await SupersededFamilyFile.ReadAsync(outgoingFolder, Token)).ShouldBeNull();
            CredentialPair? parked = await desktop.Pairs.ReadParkedAsync(outgoingFolder, Token);
            parked.ShouldNotBeNull();
            parked.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-a-only-copy").Fingerprint);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static AppFactory CreateRemoteNode(PeerKeyMaterial serverKeys, PeerKeyMaterial callerKeys)
    {
        AppFactory server = new();
        server.ConfigureMachine(_laptopMachine, "Laptop", MachineRole.Edge);
        RemotePeerConfiguration callerPeer = new(
            _desktopMachine,
            "Desktop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://desktop.local/"), callerKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.SingleSlotLeased, [SideName.Windows, SideName.Wsl, RemoteLocalSide], RemotePeerPolicy.DefaultCommitBudget));
        server.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(serverKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([callerPeer])));
        };
        return server;
    }

    private sealed class RemoteCoordinatorFixture : IDisposable
    {
        private readonly HttpClient _http;
        private readonly CredentialMutationGate _gate = new();

        public RemoteCoordinatorFixture(
            string root,
            PeerKeyMaterial leaderKeys,
            PeerKeyMaterial remoteKeys,
            AppFactory remote,
            Func<string, bool>? dropOperation = null)
        {
            string live = Path.Combine(root, "live");
            string profiles = Path.Combine(root, "profiles");
            string appData = Path.Combine(root, "appdata");
            Directory.CreateDirectory(live);
            Directory.CreateDirectory(profiles);
            Directory.CreateDirectory(appData);

            _http = remote.CreateAnonymousClient();
            RemotePeerConfiguration remotePeer = new(
                _laptopMachine,
                "Laptop",
                new RemotePeerEndpoint(PeerTransportKind.DirectMesh, _http.BaseAddress!, remoteKeys.PublicBundle.ToPinnedString()),
                new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows, SideName.Wsl], RemotePeerPolicy.DefaultCommitBudget));
            RemotePeerRegistry registry = new([remotePeer]);
            EcdsaEcdhPeerCrypto crypto = new(leaderKeys, registry.PinnedBundles());
            IPeerTransport inner = new DirectMeshHttpsTransport(crypto, _http, registry, remote.Clock);
            IPeerTransport transport = dropOperation is null ? inner : new DroppingTransport(inner, dropOperation);

            SwitchOptions options = new(live, Path.Combine(root, ".claude.json"), profiles, appData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
            Pairs = new FileSystemCredentialPairStore(live, profiles, remote.Clock);
            Profiles = new ProfileFolderStore(profiles, NullLogger<ProfileFolderStore>.Instance);
            Journal = new RemoteSwitchJournal(appData);
            QuotaState quota = new();
            Coordinator = new RemotePeerSwitch(
                transport,
                crypto,
                new RemotePeerSwitchStorage(Pairs, Profiles, Journal, _gate, options)
                {
                    Logins = new NoLoginsRunning(),
                    Recovery = new RecoveryFiles(options, Pairs, Profiles, quota, NullLogger<RecoveryFiles>.Instance),
                    Quota = quota,
                },
                remote.Clock);
        }

        public FileSystemCredentialPairStore Pairs { get; }

        public ProfileFolderStore Profiles { get; }

        public RemoteSwitchJournal Journal { get; }

        public RemotePeerSwitch Coordinator { get; }

        public void Dispose()
        {
            Coordinator.Dispose();
            _gate.Dispose();
            _http.Dispose();
        }
    }

    private sealed class DroppingTransport(IPeerTransport inner, Func<string, bool> dropOperation) : IPeerTransport
    {
        public PeerTransportKind Kind => inner.Kind;

        public Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken) =>
            dropOperation(request.Operation)
                ? Task.FromResult(Result<PeerTransportResponse, string>.Failure("simulated drop"))
                : inner.SendAsync(request, cancellationToken);

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            inner.ProbeAsync(target, cancellationToken);
    }
}
