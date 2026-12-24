using System.Net;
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

    private static SideName RemoteLocalSide => PeerV2ImportHandler.LocalSideName;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PreSwapPendingPatchMarkerIsDiscardedWithoutOverwritingStateFileOrReportingImported()
    {
        using (PeerV2HandlerFixture fixture = new())
        {
            await fixture.WriteLiveAsync(Outgoing, "refresh-a", Token);

            string leftoverStaging = Path.Combine(fixture.Live, StagedImportCredentialPairStore.StagingFileName);
            await File.WriteAllTextAsync(leftoverStaging, CredentialFiles.Shape("refresh-b").ToJsonString(), Token);

            PeerV2PendingPatchStore store = new(fixture.AppData);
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

            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 4, 0, 0, TimeSpan.Zero));

            await using PeerV2ImportHandler handler = fixture.CreateHandler(clock);

            Result<PeerV2Protocol.PeerV2ImportStatusView, string> status =
                await handler.StatusAsync(_desktopMachine, new AccountEmail(Incoming), RemoteLocalSide, Token);
            status.IsSuccess.ShouldBeTrue(status.IsFailure ? status.Error : null);
            status.Value.Imported.ShouldBeFalse();
            handler.HasPendingWork.ShouldBeFalse();
            store.Exists.ShouldBeFalse();
            File.Exists(leftoverStaging).ShouldBeFalse();
            (await new ClaudeStateFile(fixture.StatePath).ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(Outgoing);

            Result<PeerV2Protocol.PeerV2CommitResultView, string> commit = await handler.CommitAsync(
                _desktopMachine,
                new PeerV2Protocol.PeerV2CommitBody { Email = Incoming, TargetSide = RemoteLocalSide.Value },
                Token);
            commit.IsFailure.ShouldBeTrue();
            (await new ClaudeStateFile(fixture.StatePath).ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(Outgoing);
        }
    }

    [Fact]
    public async Task AbandonedPeerImportActivelyUnwindsAndReleasesLocksAtCommitBudget()
    {
        using (PeerV2HandlerFixture fixture = new())
        {
            await fixture.WriteLiveAsync(Outgoing, "refresh-a", Token);

            PeerDrainTests.TimerDrivenClock clock = new(new DateTimeOffset(2026, 12, 20, 4, 0, 0, TimeSpan.Zero));

            await using PeerV2ImportHandler handler = fixture.CreateHandler(clock);

            PeerV2Protocol.PeerV2ImportRequestBody importBody = SealedImports.Body(fixture.DesktopCrypto, _laptopMachine, Incoming, RemoteLocalSide, "refresh-b");

            Result<PeerV2Protocol.PeerV2ImportAnswerView, string> imported = await handler.ImportAsync(_desktopMachine, importBody, Token);
            imported.IsSuccess.ShouldBeTrue(imported.IsFailure ? imported.Error : null);
            handler.HasPendingWork.ShouldBeTrue();
            string stagingPath = Path.Combine(fixture.Live, StagedImportCredentialPairStore.StagingFileName);
            File.Exists(stagingPath).ShouldBeTrue();
            Directory.Exists(Path.Combine(fixture.Live, OAuthRefreshLock.DirectoryName)).ShouldBeTrue();
            await Should.ThrowAsync<TimeoutException>(() => fixture.Gate.AcquireAsync(TimeSpan.Zero, Token));

            clock.Advance(handler.CommitBudget);

            handler.HasPendingWork.ShouldBeFalse();
            File.Exists(stagingPath).ShouldBeFalse();
            Directory.Exists(Path.Combine(fixture.Live, OAuthRefreshLock.DirectoryName)).ShouldBeFalse();

            using IDisposable gatePermit = await fixture.Gate.AcquireAsync(TimeSpan.Zero, Token);
            gatePermit.ShouldNotBeNull();

            OAuthRefreshLock probeRefreshLock = new(fixture.Live, clock);
            Result<IAsyncDisposable, string> lockReacquired = await probeRefreshLock.AcquireAsync(TimeSpan.Zero, Token);
            lockReacquired.IsSuccess.ShouldBeTrue(lockReacquired.IsFailure ? lockReacquired.Error : null);
            await lockReacquired.Value.DisposeAsync();

            Result<PeerV2Protocol.PeerV2CommitResultView, string> lateCommit = await handler.CommitAsync(
                _desktopMachine,
                new PeerV2Protocol.PeerV2CommitBody { Email = Incoming, TargetSide = RemoteLocalSide.Value },
                Token);
            lateCommit.IsFailure.ShouldBeTrue();
        }
    }

    [Fact]
    public async Task AFailureBeforeTheSwapKeepsTheLiveAccountAndReleasesTheLocks()
    {
        using PeerV2HandlerFixture fixture = new();
        string journals = Path.Combine(fixture.AppData, "state");
        try
        {
            await fixture.WriteLiveAsync(Outgoing, "refresh-a", Token);
            await using PeerV2ImportHandler handler = fixture.CreateHandler(new FailsOncePendingClock(new PeerV2PendingPatchStore(fixture.AppData), journals));
            Result<PeerV2Protocol.PeerV2ImportAnswerView, string> imported = await handler.ImportAsync(
                _desktopMachine,
                SealedImports.Body(fixture.DesktopCrypto, _laptopMachine, Incoming, RemoteLocalSide, "refresh-b"),
                Token);
            imported.IsSuccess.ShouldBeTrue(imported.IsFailure ? imported.Error : null);

            await Should.ThrowAsync<SystemException>(() => handler.CommitAsync(
                _desktopMachine,
                new PeerV2Protocol.PeerV2CommitBody { Email = Incoming, TargetSide = RemoteLocalSide.Value },
                Token));

            (await StagedImportCredentialPairStore.ReadFreshAsync(Path.Combine(fixture.Live, FileSystemCredentialPairStore.FileName), Token))!
                .Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
            (await fixture.Gate.AcquireAsync(TimeSpan.Zero, Token)).Dispose();
            Directory.Exists(Path.Combine(fixture.Live, OAuthRefreshLock.DirectoryName)).ShouldBeFalse();

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(journals, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            await CredentialFiles.WriteAsync(fixture.Live, "refresh-a-rotated-by-cli", Token);
            await using PeerV2ImportHandler restarted = fixture.CreateHandler(new TestClock(new DateTimeOffset(2026, 12, 20, 5, 0, 0, TimeSpan.Zero)));

            (await restarted.RecoverPendingPatchAsync(Token)).IsSuccess.ShouldBeTrue();

            (await new ClaudeStateFile(fixture.StatePath).ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(Outgoing);
            restarted.HasPendingWork.ShouldBeFalse();
            File.Exists(Path.Combine(fixture.Live, StagedImportCredentialPairStore.StagingFileName)).ShouldBeFalse();
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(journals, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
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
        using (PeerV2HandlerFixture fixture = new())
        {
            await fixture.WriteLiveAsync(Outgoing, "refresh-a", Token);

            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 4, 0, 0, TimeSpan.Zero));

            await using PeerV2ImportHandler handler = fixture.CreateHandler(clock);

            RefreshTokenFingerprint incomingFp = CredentialFiles.Pair("refresh-b").Fingerprint;
            PeerV2Protocol.PeerV2ImportRequestBody importBody = SealedImports.Body(fixture.DesktopCrypto, _laptopMachine, Incoming, RemoteLocalSide, "refresh-b");
            PeerV2Protocol.PeerV2CommitBody commitBody = new() { Email = Incoming, TargetSide = RemoteLocalSide.Value };

            Result<PeerV2Protocol.PeerV2ImportAnswerView, string> firstImport = await handler.ImportAsync(_desktopMachine, importBody, Token);
            firstImport.IsSuccess.ShouldBeTrue(firstImport.IsFailure ? firstImport.Error : null);
            firstImport.Value.AlreadyImported.ShouldBeFalse();

            Result<PeerV2Protocol.PeerV2CommitResultView, string> firstCommit = await handler.CommitAsync(_desktopMachine, commitBody, Token);
            firstCommit.IsSuccess.ShouldBeTrue(firstCommit.IsFailure ? firstCommit.Error : null);

            await fixture.WriteLiveAsync(Outgoing, "refresh-a", Token);
            await new LiveOwnerRecord(fixture.AppData, clock, NullLogger.Instance).WriteAsync(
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
                Path.Combine(fixture.Live, FileSystemCredentialPairStore.FileName), Token);
            liveNow.ShouldNotBeNull();
            liveNow.Fingerprint.ShouldBe(incomingFp);
            (await new ClaudeStateFile(fixture.StatePath).ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(Incoming);
        }
    }

    [Fact]
    public async Task CommitAndPostSwapRecoveryBothUpdateLiveOwnerRecordToIncomingAccount()
    {
        using (PeerV2HandlerFixture fixture = new())
        {
            await fixture.WriteLiveAsync(Outgoing, "refresh-a", Token);

            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 5, 0, 0, TimeSpan.Zero));
            LiveOwnerRecord liveOwner = new(fixture.AppData, clock, NullLogger.Instance);
            await liveOwner.WriteAsync(
                CredentialFiles.Pair("refresh-a").Fingerprint,
                new AccountEmail(Outgoing),
                OAuthAccountBlock.FromJson(AppFactory.AccountJson(Outgoing)),
                Token);

            await using PeerV2ImportHandler handler = fixture.CreateHandler(clock);

            RefreshTokenFingerprint incomingFp = CredentialFiles.Pair("refresh-b").Fingerprint;
            PeerV2Protocol.PeerV2ImportRequestBody importBody = SealedImports.Body(fixture.DesktopCrypto, _laptopMachine, Incoming, RemoteLocalSide, "refresh-b");

            (await handler.ImportAsync(_desktopMachine, importBody, Token)).IsSuccess.ShouldBeTrue();
            (await handler.CommitAsync(_desktopMachine, new PeerV2Protocol.PeerV2CommitBody { Email = Incoming, TargetSide = RemoteLocalSide.Value }, Token)).IsSuccess.ShouldBeTrue();

            LiveOwner? afterCommit = await liveOwner.ResolveAsync(incomingFp, OAuthAccountBlock.FromJson(AppFactory.AccountJson(Incoming)), Token);
            afterCommit.ShouldNotBeNull();
            afterCommit.Email.Value.ShouldBe(Incoming);
            afterCommit.FingerprintMatched.ShouldBeTrue();

            RefreshTokenFingerprint recoveredFp = CredentialFiles.Pair("refresh-c").Fingerprint;
            await fixture.WriteLiveAsync(Outgoing, "refresh-c", Token);
            await liveOwner.WriteAsync(
                CredentialFiles.Pair("refresh-a").Fingerprint,
                new AccountEmail(Outgoing),
                OAuthAccountBlock.FromJson(AppFactory.AccountJson(Outgoing)),
                Token);
            PeerV2PendingPatchStore pendingStore = new(fixture.AppData);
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

            await using PeerV2ImportHandler restarted = fixture.CreateHandler(clock);

            Result<PeerV2Protocol.PeerV2ImportStatusView, string> recovered =
                await restarted.StatusAsync(_desktopMachine, new AccountEmail("c@example.com"), RemoteLocalSide, Token);
            recovered.IsSuccess.ShouldBeTrue(recovered.IsFailure ? recovered.Error : null);
            recovered.Value.Imported.ShouldBeTrue();

            LiveOwner? afterRecovery = await liveOwner.ResolveAsync(recoveredFp, OAuthAccountBlock.FromJson(AppFactory.AccountJson("c@example.com")), Token);
            afterRecovery.ShouldNotBeNull();
            afterRecovery.Email.Value.ShouldBe("c@example.com");
            afterRecovery.FingerprintMatched.ShouldBeTrue();
        }
    }

    [Fact]
    public async Task UnknownTargetSideIsRejectedWithoutModifyingLocalCredentials()
    {
        using (PeerV2HandlerFixture fixture = new())
        {
            await fixture.WriteLiveAsync(Outgoing, "refresh-a", Token);

            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 5, 30, 0, TimeSpan.Zero));

            await using PeerV2ImportHandler handler = fixture.CreateHandler(clock);

            PeerV2Protocol.PeerV2ImportRequestBody importBody = SealedImports.Body(fixture.DesktopCrypto, _laptopMachine, Incoming, SideName.Wsl, "refresh-b");

            Result<PeerV2Protocol.PeerV2ImportAnswerView, string> rejected = await handler.ImportAsync(_desktopMachine, importBody, Token);
            rejected.IsFailure.ShouldBeTrue();
            rejected.Error.ShouldContain("unknown target side");
            handler.HasPendingWork.ShouldBeFalse();
            File.Exists(Path.Combine(fixture.Live, StagedImportCredentialPairStore.StagingFileName)).ShouldBeFalse();

            CredentialPair? liveStill = await StagedImportCredentialPairStore.ReadFreshAsync(
                Path.Combine(fixture.Live, FileSystemCredentialPairStore.FileName), Token);
            liveStill.ShouldNotBeNull();
            liveStill.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
            (await new ClaudeStateFile(fixture.StatePath).ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(Outgoing);

            Result<PeerV2Protocol.PeerV2ImportStatusView, string> statusRejected =
                await handler.StatusAsync(_desktopMachine, new AccountEmail(Incoming), SideName.Wsl, Token);
            statusRejected.IsFailure.ShouldBeTrue();
        }
    }

    [Fact]
    public async Task DelayedAbortForEarlierImportDoesNotCancelUnrelatedActiveImport()
    {
        using (PeerV2HandlerFixture fixture = new())
        {
            await fixture.WriteLiveAsync(Outgoing, "refresh-a", Token);

            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 5, 30, 0, TimeSpan.Zero));

            await using PeerV2ImportHandler handler = fixture.CreateHandler(clock);

            RefreshTokenFingerprint incomingFp = CredentialFiles.Pair("refresh-b").Fingerprint;
            PeerV2Protocol.PeerV2ImportRequestBody importBody = SealedImports.Body(fixture.DesktopCrypto, _laptopMachine, Incoming, RemoteLocalSide, "refresh-b");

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
                Path.Combine(fixture.Live, FileSystemCredentialPairStore.FileName), Token);
            liveNow.ShouldNotBeNull();
            liveNow.Fingerprint.ShouldBe(incomingFp);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PostSwapRecoveryPatchesForwardOnlyWhenSwappedOrLiveMatchesIncoming(bool markerSwapped)
    {
        using (PeerV2HandlerFixture fixture = new())
        {
            await fixture.WriteLiveAsync(Outgoing, "refresh-rotated-by-cli", Token);
            string stagingPath = Path.Combine(fixture.Live, StagedImportCredentialPairStore.StagingFileName);
            await File.WriteAllTextAsync(stagingPath, CredentialFiles.Shape("refresh-b").ToJsonString(), Token);

            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 5, 50, 0, TimeSpan.Zero));
            LiveOwnerRecord liveOwner = new(fixture.AppData, clock, NullLogger.Instance);
            await liveOwner.WriteAsync(
                CredentialFiles.Pair("refresh-a").Fingerprint,
                new AccountEmail(Outgoing),
                OAuthAccountBlock.FromJson(AppFactory.AccountJson(Outgoing)),
                Token);

            PeerV2PendingPatchStore store = new(fixture.AppData);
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

            await using PeerV2ImportHandler handler = fixture.CreateHandler(clock);

            Result<PeerV2Protocol.PeerV2ImportStatusView, string> status =
                await handler.StatusAsync(_desktopMachine, new AccountEmail(Incoming), RemoteLocalSide, Token);
            status.IsSuccess.ShouldBeTrue(status.IsFailure ? status.Error : null);
            store.Exists.ShouldBeFalse();
            if (markerSwapped)
            {
                status.Value.Imported.ShouldBeTrue();
                (await new ClaudeStateFile(fixture.StatePath).ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(Incoming);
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
                (await new ClaudeStateFile(fixture.StatePath).ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(Outgoing);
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
        using (PeerV2HandlerFixture fixture = new())
        {
            await fixture.WriteLiveAsync(Outgoing, "refresh-a", Token);

            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 6, 20, 0, TimeSpan.Zero));
            SwitchJournal localJournal = new(fixture.AppData);
            await localJournal.WriteAsync(
                new SwitchJournalEntry(
                    new AccountEmail(Outgoing),
                    CredentialFiles.Pair("refresh-a").Fingerprint,
                    Path.Combine(fixture.Root, "profiles", Outgoing),
                    new AccountEmail(Incoming),
                    CredentialFiles.Pair("refresh-b").Fingerprint,
                    Path.Combine(fixture.Root, "profiles", Incoming),
                    SwitchStep.Planned,
                    clock.GetUtcNow()),
                Token);

            await using PeerV2ImportHandler handler = fixture.CreateHandler(clock);

            PeerV2Protocol.PeerV2ImportRequestBody importBody = SealedImports.Body(fixture.DesktopCrypto, _laptopMachine, Incoming, RemoteLocalSide, "refresh-b");

            Result<PeerV2Protocol.PeerV2ImportAnswerView, string> refused = await handler.ImportAsync(_desktopMachine, importBody, Token);

            refused.IsFailure.ShouldBeTrue();
            refused.Error.ShouldContain("switch journal");
            handler.HasPendingWork.ShouldBeFalse();
            File.Exists(Path.Combine(fixture.Live, StagedImportCredentialPairStore.StagingFileName)).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task PeerImportUsesRecordedLiveOwnerRatherThanStaleStateFileBlockForOutgoingExport()
    {
        using (PeerV2HandlerFixture fixture = new())
        {
            const string realLiveEmail = "real@example.com";
            await fixture.WriteLiveAsync(Outgoing, "refresh-real", Token);

            TestClock clock = new(new DateTimeOffset(2026, 12, 20, 6, 20, 0, TimeSpan.Zero));
            LiveOwnerRecord liveOwner = new(fixture.AppData, clock, NullLogger.Instance);
            System.Text.Json.Nodes.JsonObject realBlock = AppFactory.AccountJson(realLiveEmail);
            await liveOwner.WriteAsync(
                CredentialFiles.Pair("refresh-real").Fingerprint,
                new AccountEmail(realLiveEmail),
                OAuthAccountBlock.FromJson(realBlock),
                Token);

            await using PeerV2ImportHandler handler = fixture.CreateHandler(clock);

            PeerV2Protocol.PeerV2ImportRequestBody importBody = SealedImports.Body(fixture.DesktopCrypto, _laptopMachine, Incoming, RemoteLocalSide, "refresh-b");

            Result<PeerV2Protocol.PeerV2ImportAnswerView, string> answer = await handler.ImportAsync(_desktopMachine, importBody, Token);

            answer.IsSuccess.ShouldBeTrue(answer.IsFailure ? answer.Error : null);
            answer.Value.Outgoing.ShouldBe(realLiveEmail);
            answer.Value.OutgoingAccount!["emailAddress"]!.GetValue<string>().ShouldBe(realLiveEmail);

            byte[] expectedExportAad = PeerV2Protocol.ExportAad(
                realLiveEmail,
                RemoteLocalSide.Value,
                CredentialFiles.Pair("refresh-real").Fingerprint.Sha256Hex);
            Result<ReadOnlyMemory<byte>, string> unsealed = fixture.DesktopCrypto.Unseal(
                PeerV2Protocol.FromWire(answer.Value.SealedExport).Value,
                _laptopMachine,
                expectedExportAad);
            unsealed.IsSuccess.ShouldBeTrue(unsealed.IsFailure ? unsealed.Error : null);
        }
    }

    private sealed class FailsOncePendingClock(PeerV2PendingPatchStore pending, string journals) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            if (!pending.Exists)
            {
                return new DateTimeOffset(2026, 12, 20, 4, 0, 0, TimeSpan.Zero);
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(journals, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }

            throw new IOException("the disk stopped answering");
        }
    }
}
