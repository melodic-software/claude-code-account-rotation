using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Quota;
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

public sealed class RemotePeerSwitchTests
{
    private const string Outgoing = "a@example.com";
    private const string Incoming = "b@example.com";
    private static readonly MachineId _desktopMachine = MachineId.Parse("desktop-01").Value;
    private static readonly MachineId _laptopMachine = MachineId.Parse("laptop-01").Value;

    private static SideName RemoteLocalSide => PeerV2ImportHandler.LocalSideName;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FullTwoPhaseSealedSwitchMovesIncomingToRemoteAndParksVerifiedExport()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateRemoteNode(laptopKeys, desktopKeys, PeerScope.SingleSlotLeased);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        using LeaderHarness desktop = new(desktopKeys, laptopKeys, laptop);
        await desktop.SeedParkedAsync(Incoming, "refresh-b", Token);

        TargetId target = new(_laptopMachine, RemoteLocalSide);
        Result<RemoteSwitchOutcome, SwitchRefusal> outcome =
            await desktop.Coordinator.SwitchToAsync(target, AccountEmail.Parse(Incoming).Value, Token);

        outcome.IsSuccess.ShouldBeTrue(outcome.IsFailure ? outcome.Error.ToString() : null);
        outcome.Value.Now.Value.ShouldBe(Incoming);
        outcome.Value.ParkedAs?.Value.ShouldBe(Outgoing);

        CredentialPair? laptopLive = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(laptop.LiveDirectory, FileSystemCredentialPairStore.FileName), Token);
        laptopLive!.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
        (await new ClaudeStateFile(laptop.StateFilePath).ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(Incoming);
        System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(laptop.StateFilePath, Token))!["hasCompletedOnboarding"]!.GetValue<bool>().ShouldBeTrue();

        CredentialPair? desktopParkedOutgoing = await desktop.Pairs.ReadParkedAsync(desktop.Profiles.FolderPathFor(new AccountEmail(Outgoing)), Token);
        desktopParkedOutgoing!.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);

        HolderRecord? incomingHolder = await HolderRecordFile.ReadAsync(desktop.Profiles.FolderPathFor(new AccountEmail(Incoming)), Token);
        incomingHolder.ShouldNotBeNull();
        incomingHolder.Machine.ShouldBe(_laptopMachine);
        incomingHolder.Side.ShouldBe(RemoteLocalSide);

        (await desktop.Journal.ReadOpenAsync(Token)).ShouldBeNull();
        Directory.Exists(desktop.Coordinator.RemoteMailboxPath(target)).ShouldBeFalse();
    }

    [Fact]
    public async Task ExportSha256MismatchAbortsCleanlyWithoutLosingRemoteLivePair()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateRemoteNode(laptopKeys, desktopKeys, PeerScope.SingleSlotLeased);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        using LeaderHarness desktop = new(desktopKeys, laptopKeys, laptop, intercept: response =>
        {
            if (response.Operation == "POST /api/peer/v2/import")
            {
                PeerV2Protocol.PeerV2ImportAnswerView view = JsonSerializer.Deserialize<PeerV2Protocol.PeerV2ImportAnswerView>(
                    response.Response.Payload.Span, PeerV2Protocol.JsonOptions)!;
                view.ExportedFingerprint = CredentialFiles.Pair("refresh-tampered").Fingerprint.Sha256Hex;
                return response.Response with { Payload = JsonSerializer.SerializeToUtf8Bytes(view, PeerV2Protocol.JsonOptions) };
            }

            return response.Response;
        });
        await desktop.SeedParkedAsync(Incoming, "refresh-b", Token);

        TargetId target = new(_laptopMachine, RemoteLocalSide);
        Result<RemoteSwitchOutcome, SwitchRefusal> outcome =
            await desktop.Coordinator.SwitchToAsync(target, AccountEmail.Parse(Incoming).Value, Token);

        outcome.IsFailure.ShouldBeTrue();
        outcome.Error.ShouldBe(SwitchRefusal.ExportNotVerified);

        CredentialPair? laptopLive = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(laptop.LiveDirectory, FileSystemCredentialPairStore.FileName), Token);
        laptopLive!.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);

        CredentialPair? reclaimedIncoming = await desktop.Pairs.ReadParkedAsync(desktop.Profiles.FolderPathFor(new AccountEmail(Incoming)), Token);
        reclaimedIncoming!.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
        (await desktop.Journal.ReadOpenAsync(Token)).ShouldBeNull();
    }

    [Fact]
    public async Task TimeoutDuringCommitLeavesJournalOpenWithoutBlindCancelAndReconcilesForward()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateRemoteNode(laptopKeys, desktopKeys, PeerScope.SingleSlotLeased);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        bool dropCommitReply = true;
        using LeaderHarness desktop = new(desktopKeys, laptopKeys, laptop, dropOperation: op =>
        {
            if (op == "POST /api/peer/v2/import/commit" && dropCommitReply)
            {
                dropCommitReply = false;
                return true;
            }

            return false;
        });
        await desktop.SeedParkedAsync(Incoming, "refresh-b", Token);

        TargetId target = new(_laptopMachine, RemoteLocalSide);
        Result<RemoteSwitchOutcome, SwitchRefusal> stalled =
            await desktop.Coordinator.SwitchToAsync(target, AccountEmail.Parse(Incoming).Value, Token);

        stalled.IsFailure.ShouldBeTrue();
        stalled.Error.ShouldBe(SwitchRefusal.SideOffline);
        (await desktop.Journal.ReadOpenAsync(Token)).ShouldNotBeNull();

        RemoteSwitchReconciliation reconciled = await desktop.Coordinator.ReconcileAsync(Token);

        reconciled.Resolved.ShouldBeTrue(reconciled.Outcome);
        (await desktop.Journal.ReadOpenAsync(Token)).ShouldBeNull();
        CredentialPair? laptopLive = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(laptop.LiveDirectory, FileSystemCredentialPairStore.FileName), Token);
        laptopLive!.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
        CredentialPair? desktopParkedOutgoing = await desktop.Pairs.ReadParkedAsync(desktop.Profiles.FolderPathFor(new AccountEmail(Outgoing)), Token);
        desktopParkedOutgoing!.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
    }

    [Fact]
    public async Task TimeoutBeforeImportLeavesJournalOpenAndReconcilesBackwardWhenRemoteConfirmsNotImported()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateRemoteNode(laptopKeys, desktopKeys, PeerScope.SingleSlotLeased);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        bool dropImport = true;
        using LeaderHarness desktop = new(desktopKeys, laptopKeys, laptop, dropOperation: op =>
        {
            if (op == "POST /api/peer/v2/import" && dropImport)
            {
                dropImport = false;
                return true;
            }

            return false;
        });
        await desktop.SeedParkedAsync(Incoming, "refresh-b", Token);

        TargetId target = new(_laptopMachine, RemoteLocalSide);
        Result<RemoteSwitchOutcome, SwitchRefusal> stalled =
            await desktop.Coordinator.SwitchToAsync(target, AccountEmail.Parse(Incoming).Value, Token);

        stalled.Error.ShouldBe(SwitchRefusal.SideOffline);
        (await desktop.Journal.ReadOpenAsync(Token)).ShouldNotBeNull();

        RemoteSwitchReconciliation reconciled = await desktop.Coordinator.ReconcileAsync(Token);

        reconciled.Resolved.ShouldBeTrue(reconciled.Outcome);
        (await desktop.Journal.ReadOpenAsync(Token)).ShouldBeNull();
        CredentialPair? reclaimed = await desktop.Pairs.ReadParkedAsync(desktop.Profiles.FolderPathFor(new AccountEmail(Incoming)), Token);
        reclaimed!.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
    }

    [Fact]
    public async Task IncompatibleProtocolVersionBelowV2IsRefusedCleanlyAndAppVersionDriftIsNonBlocking()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateRemoteNode(laptopKeys, desktopKeys, PeerScope.SingleSlotLeased);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        int overrideProtocol = 1;
        string overrideAppVersion = "0.0.0-drifted";
        using LeaderHarness desktop = new(desktopKeys, laptopKeys, laptop, intercept: item =>
        {
            if (item.Operation == "GET /api/peer/v2/dashboard")
            {
                PeerV2Protocol.PeerV2DashboardView view = JsonSerializer.Deserialize<PeerV2Protocol.PeerV2DashboardView>(
                    item.Response.Payload.Span, PeerV2Protocol.JsonOptions)!;
                view.ProtocolVersion = overrideProtocol;
                view.AppVersion = overrideAppVersion;
                return item.Response with { Payload = JsonSerializer.SerializeToUtf8Bytes(view, PeerV2Protocol.JsonOptions) };
            }

            return item.Response;
        });
        await desktop.SeedParkedAsync(Incoming, "refresh-b", Token);

        TargetId target = new(_laptopMachine, RemoteLocalSide);
        Result<RemoteSwitchOutcome, SwitchRefusal> refused =
            await desktop.Coordinator.SwitchToAsync(target, AccountEmail.Parse(Incoming).Value, Token);
        refused.Error.ShouldBe(SwitchRefusal.SideOffline);

        overrideProtocol = 2;
        Result<RemoteSwitchOutcome, SwitchRefusal> succeeded =
            await desktop.Coordinator.SwitchToAsync(target, AccountEmail.Parse(Incoming).Value, Token);
        succeeded.IsSuccess.ShouldBeTrue();
        succeeded.Value.VersionDrift.ShouldNotBeNull();
        succeeded.Value.VersionDrift.ShouldContain("0.0.0-drifted");
    }

    [Fact]
    public async Task HierarchicalRelayTargetsRemoteMachinesWslChildFollower()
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
            new RemotePeerPolicy(PeerScope.SingleSlotLeased, [SideName.Windows, SideName.Wsl, RemoteLocalSide], RemotePeerPolicy.DefaultCommitBudget));
        laptop.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(laptopKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([desktopPeer])));
            services.Replace(ServiceDescriptor.Singleton(new PeerRegistry([new Peer(new HttpPeerRotationInstance(SideName.Wsl, toWsl), null, laptopWsl.Roots.Store)])));
        };

        using LeaderHarness desktop = new(desktopKeys, laptopKeys, laptop);
        await desktop.SeedParkedAsync(Incoming, "refresh-b", Token);

        TargetId target = new(_laptopMachine, SideName.Wsl);
        Result<RemoteSwitchOutcome, SwitchRefusal> outcome =
            await desktop.Coordinator.SwitchToAsync(target, AccountEmail.Parse(Incoming).Value, Token);

        outcome.IsSuccess.ShouldBeTrue(outcome.IsFailure ? outcome.Error.ToString() : null);
        outcome.Value.Now.Value.ShouldBe(Incoming);
        outcome.Value.ParkedAs?.Value.ShouldBe(Outgoing);

        CredentialPair? wslLive = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(laptopWsl.Roots.LiveDirectory, FileSystemCredentialPairStore.FileName), Token);
        wslLive.ShouldNotBeNull();
        wslLive.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);

        CredentialPair? desktopParked = await desktop.Pairs.ReadParkedAsync(desktop.Profiles.FolderPathFor(new AccountEmail(Outgoing)), Token);
        desktopParked!.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-wsl-a").Fingerprint);
    }

    [Fact]
    public async Task OfflineChildImportStatusFailsClosedWith503AndReconcileNeverFalseUnclaims()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using FollowerAppFactory laptopWsl = new();
        await laptopWsl.Roots.WriteLiveAsync(Outgoing, "refresh-wsl-a", Token);

        SideEndpointTests.PeerLink wslLink = new() { Offline = true };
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

        using LeaderHarness desktop = new(desktopKeys, laptopKeys, laptop);
        await desktop.SeedParkedAsync(Incoming, "refresh-b", Token);

        TargetId target = new(_laptopMachine, SideName.Wsl);
        string incomingFolder = desktop.Profiles.FolderPathFor(new AccountEmail(Incoming));
        RefreshTokenFingerprint incomingFp = CredentialFiles.Pair("refresh-b").Fingerprint;
        Directory.CreateDirectory(desktop.Coordinator.RemoteMailboxPath(target));
        File.Move(
            Path.Combine(incomingFolder, FileSystemCredentialPairStore.FileName),
            desktop.Coordinator.RemoteClaimedPath(target, incomingFolder));
        await HolderRecordFile.WriteAsync(incomingFolder, new HolderRecord(SideName.Wsl, incomingFp, laptop.Clock.GetUtcNow(), _laptopMachine), Token);
        await desktop.Journal.WriteAsync(
            new RemoteSwitchJournalEntry(
                target,
                new RemoteSwitchSlotRef(new AccountEmail(Incoming), incomingFp, incomingFolder),
                Outgoing: null,
                WslSwitchStep.Claimed,
                laptop.Clock.GetUtcNow()),
            Token);

        RemoteSwitchReconciliation reconciled = await desktop.Coordinator.ReconcileAsync(Token);

        reconciled.Resolved.ShouldBeFalse();
        (await desktop.Journal.ReadOpenAsync(Token)).ShouldNotBeNull();
        File.Exists(Path.Combine(incomingFolder, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();
        File.Exists(desktop.Coordinator.RemoteClaimedPath(target, incomingFolder)).ShouldBeTrue();
    }

    [Fact]
    public async Task ImportedJournalCompletesParkForwardEvenWhileRemotePeerIsOffline()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateRemoteNode(laptopKeys, desktopKeys, PeerScope.SingleSlotLeased);

        using LeaderHarness desktop = new(desktopKeys, laptopKeys, laptop, dropOperation: static _ => true);
        TargetId target = new(_laptopMachine, RemoteLocalSide);
        string incomingFolder = desktop.Profiles.FolderPathFor(new AccountEmail(Incoming));
        string outgoingFolder = desktop.Profiles.FolderPathFor(new AccountEmail(Outgoing));
        Directory.CreateDirectory(incomingFolder);
        Directory.CreateDirectory(desktop.Coordinator.RemoteMailboxPath(target));

        RefreshTokenFingerprint incomingFp = CredentialFiles.Pair("refresh-b").Fingerprint;
        RefreshTokenFingerprint outgoingFp = CredentialFiles.Pair("refresh-a").Fingerprint;
        await File.WriteAllTextAsync(desktop.Coordinator.RemoteClaimedPath(target, incomingFolder), CredentialFiles.Shape("refresh-b").ToJsonString(), Token);
        await File.WriteAllTextAsync(desktop.Coordinator.RemoteExportPath(target, outgoingFolder), CredentialFiles.Shape("refresh-a").ToJsonString(), Token);
        await HolderRecordFile.WriteAsync(outgoingFolder, new HolderRecord(RemoteLocalSide, outgoingFp, laptop.Clock.GetUtcNow(), _laptopMachine), Token);
        await desktop.Journal.WriteAsync(
            new RemoteSwitchJournalEntry(
                target,
                new RemoteSwitchSlotRef(new AccountEmail(Incoming), incomingFp, incomingFolder),
                new RemoteSwitchSlotRef(new AccountEmail(Outgoing), outgoingFp, outgoingFolder, AppFactory.AccountJson(Outgoing)),
                WslSwitchStep.Imported,
                laptop.Clock.GetUtcNow()),
            Token);

        RemoteSwitchReconciliation reconciled = await desktop.Coordinator.ReconcileAsync(Token);

        reconciled.Resolved.ShouldBeTrue(reconciled.Outcome);
        (await desktop.Journal.ReadOpenAsync(Token)).ShouldBeNull();
        CredentialPair? parked = await desktop.Pairs.ReadParkedAsync(outgoingFolder, Token);
        parked!.Fingerprint.ShouldBe(outgoingFp);
        (await HolderRecordFile.ReadAsync(outgoingFolder, Token)).ShouldBeNull();
        File.Exists(desktop.Coordinator.RemoteClaimedPath(target, incomingFolder)).ShouldBeFalse();
    }

    [Fact]
    public async Task CommitRetryCompletesPendingOAuthAccountPatchAfterInitialStateFileFailure()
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

            int patchAttempts = 0;
            ClaudeStateFile flakyState = new(statePath, _ =>
            {
                if (Interlocked.Increment(ref patchAttempts) == 1)
                {
                    throw new IOException("simulated transient state-file lock");
                }

                return Task.CompletedTask;
            });

            using var desktopKeys = PeerKeyMaterial.Generate();
            using var laptopKeys = PeerKeyMaterial.Generate();
            EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_laptopMachine] = laptopKeys.PublicBundle });
            EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });
            using CredentialMutationGate gate = new();
            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 4, 0, 0, TimeSpan.Zero));
            SwitchOptions options = new(live, statePath, profiles, appData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
            ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(root, appData, live);

            using PeerRegistry localPeers = new([]);
            await using PeerV2ImportHandler handler = new(laptopCrypto, new PeerV2ImportStorage(options, flakyState, gate, localPeers), config, clock);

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
            Result<PeerV2Protocol.PeerV2ImportAnswerView, string> imported = await handler.ImportAsync(_desktopMachine, importBody, Token);
            imported.IsSuccess.ShouldBeTrue(imported.IsFailure ? imported.Error : null);

            PeerV2Protocol.PeerV2CommitBody commitBody = new() { Email = Incoming, TargetSide = RemoteLocalSide.Value };
            Result<PeerV2Protocol.PeerV2CommitResultView, string> firstCommit = await handler.CommitAsync(_desktopMachine, commitBody, Token);
            firstCommit.IsFailure.ShouldBeTrue();
            handler.HasPendingWork.ShouldBeTrue();

            CredentialPair? swappedLive = await StagedImportCredentialPairStore.ReadFreshAsync(
                Path.Combine(live, FileSystemCredentialPairStore.FileName), Token);
            swappedLive!.Fingerprint.ShouldBe(incomingFp);
            (await new ClaudeStateFile(statePath).ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(Outgoing);

            Result<PeerV2Protocol.PeerV2CommitResultView, string> retryCommit = await handler.CommitAsync(_desktopMachine, commitBody, Token);
            retryCommit.IsSuccess.ShouldBeTrue(retryCommit.IsFailure ? retryCommit.Error : null);
            retryCommit.Value.AlreadyImported.ShouldBeTrue();
            handler.HasPendingWork.ShouldBeFalse();
            (await new ClaudeStateFile(statePath).ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(Incoming);
            System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(statePath, Token))!["hasCompletedOnboarding"]!.GetValue<bool>().ShouldBeTrue();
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
    public async Task CallerCancellationAfterSwapDoesNotAbortStateFilePatch()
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

            using var callerCts = CancellationTokenSource.CreateLinkedTokenSource(Token);
            ClaudeStateFile stateFile = new(statePath, async ct =>
            {
                ct.CanBeCanceled.ShouldBeFalse();
                await callerCts.CancelAsync();
            });

            using var desktopKeys = PeerKeyMaterial.Generate();
            using var laptopKeys = PeerKeyMaterial.Generate();
            EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_laptopMachine] = laptopKeys.PublicBundle });
            EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });
            using CredentialMutationGate gate = new();
            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 4, 0, 0, TimeSpan.Zero));
            SwitchOptions options = new(live, statePath, profiles, appData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
            ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(root, appData, live);

            using PeerRegistry localPeers = new([]);
            await using PeerV2ImportHandler handler = new(laptopCrypto, new PeerV2ImportStorage(options, stateFile, gate, localPeers), config, clock);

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
            (await handler.ImportAsync(_desktopMachine, importBody, Token)).IsSuccess.ShouldBeTrue();

            PeerV2Protocol.PeerV2CommitBody commitBody = new() { Email = Incoming, TargetSide = RemoteLocalSide.Value };
            Result<PeerV2Protocol.PeerV2CommitResultView, string> committed = await handler.CommitAsync(_desktopMachine, commitBody, callerCts.Token);
            committed.IsSuccess.ShouldBeTrue(committed.IsFailure ? committed.Error : null);
            callerCts.IsCancellationRequested.ShouldBeTrue();
            handler.HasPendingWork.ShouldBeFalse();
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
    public async Task ImportStatusReconciliationCompletesDurablePendingPatchAfterRestart()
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

            bool failStatePatch = true;
            ClaudeStateFile stateFile = new(statePath, _ =>
            {
                if (failStatePatch)
                {
                    throw new IOException("simulated persistent state-file lock");
                }

                return Task.CompletedTask;
            });

            using var desktopKeys = PeerKeyMaterial.Generate();
            using var laptopKeys = PeerKeyMaterial.Generate();
            EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_laptopMachine] = laptopKeys.PublicBundle });
            EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_desktopMachine] = desktopKeys.PublicBundle });
            using CredentialMutationGate gate = new();
            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 4, 0, 0, TimeSpan.Zero));
            SwitchOptions options = new(live, statePath, profiles, appData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
            ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(root, appData, live);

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

            using PeerRegistry firstPeers = new([]);
            await using (PeerV2ImportHandler firstProcess = new(laptopCrypto, new PeerV2ImportStorage(options, stateFile, gate, firstPeers), config, clock))
            {
                (await firstProcess.ImportAsync(_desktopMachine, importBody, Token)).IsSuccess.ShouldBeTrue();
                (await firstProcess.CommitAsync(_desktopMachine, new PeerV2Protocol.PeerV2CommitBody { Email = Incoming, TargetSide = RemoteLocalSide.Value }, Token)).IsFailure.ShouldBeTrue();
            }

            using PeerRegistry restartedPeers = new([]);
            await using PeerV2ImportHandler restarted = new(laptopCrypto, new PeerV2ImportStorage(options, stateFile, gate, restartedPeers), config, clock);
            restarted.HasPendingWork.ShouldBeTrue();

            Result<PeerV2Protocol.PeerV2ImportStatusView, string> stillBlocked =
                await restarted.StatusAsync(_desktopMachine, new AccountEmail(Incoming), RemoteLocalSide, Token);
            stillBlocked.IsFailure.ShouldBeTrue();

            failStatePatch = false;
            Result<PeerV2Protocol.PeerV2ImportStatusView, string> recovered =
                await restarted.StatusAsync(_desktopMachine, new AccountEmail(Incoming), RemoteLocalSide, Token);
            recovered.IsSuccess.ShouldBeTrue(recovered.IsFailure ? recovered.Error : null);
            recovered.Value.Imported.ShouldBeTrue();
            restarted.HasPendingWork.ShouldBeFalse();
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
    public async Task OrphanedRemoteClaimWithNoJournalRestoresSlotAndPreservesReserveMailbox()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateRemoteNode(laptopKeys, desktopKeys, PeerScope.SingleSlotLeased);

        using LeaderHarness desktop = new(desktopKeys, laptopKeys, laptop, dropOperation: static _ => true);
        TargetId target = new(_laptopMachine, SideName.Windows);
        string incomingFolder = desktop.Profiles.FolderPathFor(new AccountEmail(Incoming));
        Directory.CreateDirectory(incomingFolder);

        string mailbox = desktop.Coordinator.RemoteMailboxPath(target);
        Directory.CreateDirectory(mailbox);
        string orphanPath = desktop.Coordinator.RemoteClaimedPath(target, incomingFolder);
        await File.WriteAllTextAsync(orphanPath, CredentialFiles.Shape("refresh-orphan").ToJsonString(), Token);

        string reserveDir = desktop.Coordinator.RemoteMailboxPath(new TargetId(_laptopMachine, new SideName("reserve")));
        Directory.CreateDirectory(reserveDir);
        string reserveFile = Path.Combine(reserveDir, FileSystemCredentialPairStore.ClaimedFileName(Outgoing));
        await File.WriteAllTextAsync(reserveFile, CredentialFiles.Shape("refresh-reserve").ToJsonString(), Token);

        RemoteSwitchReconciliation reconciled = await desktop.Coordinator.ReconcileAsync(Token);

        reconciled.Resolved.ShouldBeTrue(reconciled.Outcome);
        CredentialPair? restored = await desktop.Pairs.ReadParkedAsync(incomingFolder, Token);
        restored.ShouldNotBeNull();
        restored.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-orphan").Fingerprint);
        File.Exists(orphanPath).ShouldBeFalse();
        Directory.Exists(mailbox).ShouldBeFalse();
        File.Exists(reserveFile).ShouldBeTrue();
    }

    [Fact]
    public async Task OrphanedRemoteClaimWithMatchingHolderQueriesRemoteBeforeRestoring()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateRemoteNode(laptopKeys, desktopKeys, PeerScope.SingleSlotLeased);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        using LeaderHarness desktop = new(desktopKeys, laptopKeys, laptop);
        TargetId target = new(_laptopMachine, RemoteLocalSide);
        string incomingFolder = desktop.Profiles.FolderPathFor(new AccountEmail(Incoming));
        Directory.CreateDirectory(incomingFolder);
        RefreshTokenFingerprint orphanFp = CredentialFiles.Pair("refresh-b").Fingerprint;

        string mailbox = desktop.Coordinator.RemoteMailboxPath(target);
        Directory.CreateDirectory(mailbox);
        string orphanPath = desktop.Coordinator.RemoteClaimedPath(target, incomingFolder);
        await File.WriteAllTextAsync(orphanPath, CredentialFiles.Shape("refresh-b").ToJsonString(), Token);
        await HolderRecordFile.WriteAsync(
            incomingFolder,
            new HolderRecord(RemoteLocalSide, orphanFp, laptop.Clock.GetUtcNow(), _laptopMachine),
            Token);

        RemoteSwitchReconciliation reconciled = await desktop.Coordinator.ReconcileAsync(Token);

        reconciled.Resolved.ShouldBeTrue(reconciled.Outcome);
        CredentialPair? restored = await desktop.Pairs.ReadParkedAsync(incomingFolder, Token);
        restored.ShouldNotBeNull();
        restored.Fingerprint.ShouldBe(orphanFp);
        (await HolderRecordFile.ReadAsync(incomingFolder, Token)).ShouldBeNull();
        Directory.Exists(mailbox).ShouldBeFalse();
    }

    [Fact]
    public async Task MachineSideSwitchEndpointDrivesRemotePeerSwitchAndValidatesInputs()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateRemoteNode(laptopKeys, desktopKeys, PeerScope.SingleSlotLeased);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        using HttpClient laptopHttp = laptop.CreateAnonymousClient();
        RemotePeerConfiguration laptopPeer = new(
            _laptopMachine,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, laptopHttp.BaseAddress!, laptopKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [RemoteLocalSide], RemotePeerPolicy.DefaultCommitBudget));
        RemotePeerRegistry desktopRegistry = new([laptopPeer]);
        EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, desktopRegistry.PinnedBundles());

        await using AppFactory desktop = new();
        desktop.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(desktopKeys));
            services.Replace(ServiceDescriptor.Singleton(desktopRegistry));
            services.Replace(ServiceDescriptor.Singleton<IPeerCrypto>(desktopCrypto));
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(
                new DirectMeshHttpsTransport(desktopCrypto, laptopHttp, desktopRegistry, desktop.Clock)));
        };

        await desktop.ParkedProfileAsync(Incoming, "refresh-b", Token);
        using HttpClient desktopClient = desktop.CreateMutatingClient();

        using HttpResponseMessage unknownPeer = await desktopClient.PostAsJsonAsync(
            new Uri("/api/machines/unknown-01/sides/" + RemoteLocalSide.Value + "/switch", UriKind.Relative),
            new { email = Incoming },
            Token);
        unknownPeer.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using HttpResponseMessage badEmail = await desktopClient.PostAsJsonAsync(
            new Uri("/api/machines/laptop-01/sides/" + RemoteLocalSide.Value + "/switch", UriKind.Relative),
            new { email = "not-an-email" },
            Token);
        badEmail.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using HttpResponseMessage badSide = await desktopClient.PostAsJsonAsync(
            new Uri("/api/machines/laptop-01/sides/unconfigured-side/switch", UriKind.Relative),
            new { email = Incoming },
            Token);
        badSide.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using HttpResponseMessage switched = await desktopClient.PostAsJsonAsync(
            new Uri("/api/machines/laptop-01/sides/" + RemoteLocalSide.Value + "/switch", UriKind.Relative),
            new { email = Incoming },
            Token);
        switched.StatusCode.ShouldBe(HttpStatusCode.OK);
        string switchedJson = await switched.Content.ReadAsStringAsync(Token);
        switchedJson.ShouldContain(Incoming);
        switchedJson.ShouldContain(Outgoing);

        CredentialPair? laptopLive = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(laptop.LiveDirectory, FileSystemCredentialPairStore.FileName), Token);
        laptopLive.ShouldNotBeNull();
        laptopLive.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);

        using HttpResponseMessage alreadyThere = await desktopClient.PostAsJsonAsync(
            new Uri("/api/machines/laptop-01/sides/" + RemoteLocalSide.Value + "/switch", UriKind.Relative),
            new { email = Incoming },
            Token);
        alreadyThere.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task OccupiedOutgoingSlotPreservesExistingParkedPairAndProfileAndQuarantinesSupersededExport()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateRemoteNode(laptopKeys, desktopKeys, PeerScope.SingleSlotLeased);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a-older", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        using LeaderHarness desktop = new(desktopKeys, laptopKeys, laptop);
        await desktop.SeedParkedAsync(Incoming, "refresh-b", Token);
        await desktop.SeedParkedAsync(Outgoing, "refresh-a-newer", Token);
        string outgoingFolder = desktop.Profiles.FolderPathFor(new AccountEmail(Outgoing));
        System.Text.Json.Nodes.JsonObject existingProfile = AppFactory.AccountJson(Outgoing);
        existingProfile["accountUuid"] = "00000000-0000-0000-0000-000000000999";
        await File.WriteAllTextAsync(Path.Combine(outgoingFolder, ProfileFolderStore.ProfileFileName), existingProfile.ToJsonString(), Token);

        TargetId target = new(_laptopMachine, RemoteLocalSide);
        Result<RemoteSwitchOutcome, SwitchRefusal> outcome =
            await desktop.Coordinator.SwitchToAsync(target, AccountEmail.Parse(Incoming).Value, Token);

        outcome.IsSuccess.ShouldBeTrue(outcome.IsFailure ? outcome.Error.ToString() : null);
        CredentialPair? laptopLive = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(laptop.LiveDirectory, FileSystemCredentialPairStore.FileName), Token);
        laptopLive!.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);

        CredentialPair? parkedStillNewer = await desktop.Pairs.ReadParkedAsync(outgoingFolder, Token);
        parkedStillNewer.ShouldNotBeNull();
        parkedStillNewer.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-a-newer").Fingerprint);
        string profileAfter = await File.ReadAllTextAsync(Path.Combine(outgoingFolder, ProfileFolderStore.ProfileFileName), Token);
        profileAfter.ShouldContain("00000000-0000-0000-0000-000000000999");

        string olderFpPrefix = CredentialFiles.Pair("refresh-a-older").Fingerprint.Sha256Hex[..12];
        string quarantinedFile = Path.Combine(
            desktop.Options.SupersededQuarantineDirectory,
            Outgoing,
            olderFpPrefix,
            FileSystemCredentialPairStore.FileName);
        File.Exists(quarantinedFile).ShouldBeTrue();
        (await StagedImportCredentialPairStore.ReadFreshAsync(quarantinedFile, Token))!
            .Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-a-older").Fingerprint);

        Directory.Exists(desktop.Coordinator.RemoteMailboxPath(target)).ShouldBeFalse();
        string transitRoot = Path.Combine(desktop.Options.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName);
        if (Directory.Exists(transitRoot))
        {
            Directory.GetFiles(transitRoot, "*", SearchOption.AllDirectories).ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task SwitchToAsyncReconcilesOpenJournalAtRuntimeWithoutRestartOncePeerRecovers()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateRemoteNode(laptopKeys, desktopKeys, PeerScope.SingleSlotLeased);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        bool dropImport = true;
        using LeaderHarness desktop = new(desktopKeys, laptopKeys, laptop, dropOperation: op =>
        {
            if (op == "POST /api/peer/v2/import" && dropImport)
            {
                dropImport = false;
                return true;
            }

            return false;
        });
        await desktop.SeedParkedAsync(Incoming, "refresh-b", Token);

        TargetId target = new(_laptopMachine, RemoteLocalSide);
        Result<RemoteSwitchOutcome, SwitchRefusal> stalled =
            await desktop.Coordinator.SwitchToAsync(target, AccountEmail.Parse(Incoming).Value, Token);
        stalled.IsFailure.ShouldBeTrue();
        stalled.Error.ShouldBe(SwitchRefusal.SideOffline);
        (await desktop.Journal.ReadOpenAsync(Token)).ShouldNotBeNull();

        Result<RemoteSwitchOutcome, SwitchRefusal> recoveredAndSwitched =
            await desktop.Coordinator.SwitchToAsync(target, AccountEmail.Parse(Incoming).Value, Token);

        recoveredAndSwitched.IsSuccess.ShouldBeTrue(recoveredAndSwitched.IsFailure ? recoveredAndSwitched.Error.ToString() : null);
        (await desktop.Journal.ReadOpenAsync(Token)).ShouldBeNull();
        CredentialPair? laptopLive = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(laptop.LiveDirectory, FileSystemCredentialPairStore.FileName), Token);
        laptopLive!.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
    }

    [Fact]
    public async Task ActiveLoginAgainstIncomingFolderBlocksRemoteSwitch()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateRemoteNode(laptopKeys, desktopKeys, PeerScope.SingleSlotLeased);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        using LeaderHarness desktop = new(desktopKeys, laptopKeys, laptop);
        await desktop.SeedParkedAsync(Incoming, "refresh-b", Token);
        string incomingFolder = desktop.Profiles.FolderPathFor(new AccountEmail(Incoming));
        desktop.ActiveLogin.ActiveFolder = incomingFolder;

        TargetId target = new(_laptopMachine, RemoteLocalSide);
        Result<RemoteSwitchOutcome, SwitchRefusal> refused =
            await desktop.Coordinator.SwitchToAsync(target, AccountEmail.Parse(Incoming).Value, Token);

        refused.IsFailure.ShouldBeTrue();
        refused.Error.ShouldBe(SwitchRefusal.LoginInProgress);
        (await desktop.Pairs.ReadParkedAsync(incomingFolder, Token))!.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
        (await HolderRecordFile.ReadAsync(incomingFolder, Token)).ShouldBeNull();
        (await desktop.Journal.ReadOpenAsync(Token)).ShouldBeNull();
    }

    private static AppFactory CreateRemoteNode(PeerKeyMaterial serverKeys, PeerKeyMaterial callerKeys, PeerScope scope)
    {
        AppFactory server = new();
        server.ConfigureMachine(_laptopMachine, "Laptop", MachineRole.Edge);
        RemotePeerConfiguration callerPeer = new(
            _desktopMachine,
            "Desktop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://desktop.local/"), callerKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(scope, [SideName.Windows, SideName.Wsl, RemoteLocalSide], RemotePeerPolicy.DefaultCommitBudget));
        server.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(serverKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([callerPeer])));
        };
        return server;
    }

    private sealed class LeaderHarness : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        private readonly HttpClient _http;
        private readonly CredentialMutationGate _gate = new();

        public LeaderHarness(
            PeerKeyMaterial leaderKeys,
            PeerKeyMaterial remoteKeys,
            AppFactory remote,
            Func<(string Operation, PeerTransportResponse Response), PeerTransportResponse>? intercept = null,
            Func<string, bool>? dropOperation = null)
        {
            string live = Path.Combine(_root, "live");
            string profiles = Path.Combine(_root, "profiles");
            string appData = Path.Combine(_root, "appdata");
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
            IPeerTransport transport = intercept is null && dropOperation is null
                ? inner
                : new InterceptingTransport(inner, intercept, dropOperation);

            Options = new SwitchOptions(live, Path.Combine(_root, ".claude.json"), profiles, appData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
            Pairs = new FileSystemCredentialPairStore(live, profiles, remote.Clock);
            Profiles = new ProfileFolderStore(profiles, NullLogger<ProfileFolderStore>.Instance);
            Journal = new RemoteSwitchJournal(appData);
            ActiveLogin = new ActiveLoginStub();
            QuotaState quota = new();
            Coordinator = new RemotePeerSwitch(
                transport,
                crypto,
                new RemotePeerSwitchStorage(Pairs, Profiles, Journal, _gate, Options)
                {
                    Logins = ActiveLogin,
                    Recovery = new RecoveryFiles(Options, Pairs, Profiles, quota, NullLogger<RecoveryFiles>.Instance),
                    Quota = quota,
                },
                remote.Clock);
        }

        public ActiveLoginStub ActiveLogin { get; }

        public SwitchOptions Options { get; }

        public FileSystemCredentialPairStore Pairs { get; }

        public ProfileFolderStore Profiles { get; }

        public RemoteSwitchJournal Journal { get; }

        public RemotePeerSwitch Coordinator { get; }

        public async Task SeedParkedAsync(string email, string refreshToken, CancellationToken cancellationToken)
        {
            string folder = Profiles.FolderPathFor(new AccountEmail(email));
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(
                Path.Combine(folder, FileSystemCredentialPairStore.FileName),
                CredentialFiles.Shape(refreshToken).ToJsonString(),
                cancellationToken);
            await File.WriteAllTextAsync(
                Path.Combine(folder, ProfileFolderStore.ProfileFileName),
                AppFactory.AccountJson(email).ToJsonString(),
                cancellationToken);
        }

        public void Dispose()
        {
            Coordinator.Dispose();
            _gate.Dispose();
            _http.Dispose();
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
    }

    private sealed class InterceptingTransport(
        IPeerTransport inner,
        Func<(string Operation, PeerTransportResponse Response), PeerTransportResponse>? intercept,
        Func<string, bool>? dropOperation) : IPeerTransport
    {
        public PeerTransportKind Kind => inner.Kind;

        public async Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken)
        {
            if (dropOperation?.Invoke(request.Operation) == true)
            {
                return Result<PeerTransportResponse, string>.Failure("simulated network timeout");
            }

            Result<PeerTransportResponse, string> answer = await inner.SendAsync(request, cancellationToken);
            if (answer.IsSuccess && intercept is not null)
            {
                return Result<PeerTransportResponse, string>.Success(intercept((request.Operation, answer.Value)));
            }

            return answer;
        }

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            inner.ProbeAsync(target, cancellationToken);
    }

    private sealed class ActiveLoginStub : ILoginSessionRunner
    {
        public string? ActiveFolder { get; set; }

        public bool IsRunningAgainst(string folderPath) =>
            ActiveFolder is not null
            && string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(ActiveFolder)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        public Task<Result<LoginSession, string>> StartAsync(
            AccountEmail email,
            string folderPath,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Result<LoginSession, string>> SubmitCodeAsync(
            LoginSessionId id,
            string code,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public LoginSession? Status(LoginSessionId id) => null;
    }
}
