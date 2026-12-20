using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Fleet.Edge;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

public sealed class TravelReserveRecoveryTests
{
    private static readonly MachineId _primaryMachine = MachineId.Parse("desktop-01").Value;
    private static readonly MachineId _edgeMachine = MachineId.Parse("laptop-01").Value;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SwitchLocalWithReserveUsesRecordedLiveOwnerInsteadOfStaleStateFileEmail()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory edge = new(sharedStore: true);
        JsonObject config = JsonNode.Parse(await File.ReadAllTextAsync(edge.ConfigPath, Token))!.AsObject();
        config["machine"] = new JsonObject
        {
            ["id"] = _edgeMachine.Value,
            ["label"] = "laptop-01",
            ["role"] = "edge",
            ["travelReserve"] = new JsonObject { ["maxSlots"] = 2 },
        };
        config["remotePeers"] = new JsonArray(new JsonObject
        {
            ["machine"] = _primaryMachine.Value,
            ["label"] = _primaryMachine.Value,
            ["transport"] = "directMesh",
            ["baseUrl"] = "https://localhost/",
            ["pinnedPublicKey"] = primaryKeys.PublicBundle.ToPinnedString(),
            ["scope"] = "fullOperator",
            ["sides"] = new JsonArray("windows", "wsl", "reserve"),
        });
        await File.WriteAllTextAsync(edge.ConfigPath, config.ToJsonString(), Token);
        edge.Overrides = services => services.Replace(ServiceDescriptor.Singleton(edgeKeys));

        AccountEmail realLive = new("real-live@example.com");
        AccountEmail staleEmail = new("stale-session@example.com");
        AccountEmail reserveEmail = new("reserve1@example.com");

        await CredentialFiles.WriteAsync(edge.LiveDirectory, "refresh-real-live", Token);
        RefreshTokenFingerprint realLiveFp = CredentialFiles.Pair("refresh-real-live").Fingerprint;
        await edge.ParkedProfileAsync(reserveEmail.Value, "refresh-reserve-1", Token);

        LiveOwnerRecord ownerFile = new(edge.AppData, edge.Clock, NullLogger.Instance);
        await ownerFile.WriteAsync(
            realLiveFp,
            realLive,
            OAuthAccountBlock.FromJson(AppFactory.AccountJson(realLive.Value)),
            Token);

        await edge.WriteStateFileAsync(staleEmail.Value, Token);

        TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();
        Result<AccountEmail, string> switched = await edgeReserve.SwitchLocalWithReserveAsync(reserveEmail, Token);
        switched.IsSuccess.ShouldBeTrue(switched.IsFailure ? switched.Error : null);

        CredentialPair? parkedUnderReal = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(edge.ProfilesRoot, realLive.Value, FileSystemCredentialPairStore.FileName), Token);
        parkedUnderReal.ShouldNotBeNull();
        parkedUnderReal.Fingerprint.ShouldBe(realLiveFp);

        File.Exists(Path.Combine(edge.ProfilesRoot, staleEmail.Value, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();

        OAuthAccountBlock? patchedState = await new ClaudeStateFile(edge.StateFilePath).ReadAccountBlockAsync(Token);
        patchedState!.Email.ShouldBe(reserveEmail);
        JsonObject ownerJson = JsonNode.Parse(await File.ReadAllTextAsync(LiveOwnerRecord.PathUnder(edge.AppData), Token))!.AsObject();
        ownerJson["email"]!.GetValue<string>().ShouldBe(reserveEmail.Value);
    }

    [Fact]
    public async Task OrphanedReserveTransitFileWithoutHolderRecordIsRestoredAndCheckoutSucceeds()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = new(sharedStore: true);
        JsonObject config = JsonNode.Parse(await File.ReadAllTextAsync(primary.ConfigPath, Token))!.AsObject();
        config["machine"] = new JsonObject
        {
            ["id"] = _primaryMachine.Value,
            ["label"] = "desktop-01",
            ["role"] = "primary",
            ["travelReserve"] = new JsonObject { ["maxSlots"] = 2 },
        };
        config["remotePeers"] = new JsonArray(new JsonObject
        {
            ["machine"] = _edgeMachine.Value,
            ["label"] = _edgeMachine.Value,
            ["transport"] = "directMesh",
            ["baseUrl"] = "https://localhost/",
            ["pinnedPublicKey"] = edgeKeys.PublicBundle.ToPinnedString(),
            ["scope"] = "singleSlotLeased",
            ["sides"] = new JsonArray("windows", "wsl", "reserve"),
        });
        await File.WriteAllTextAsync(primary.ConfigPath, config.ToJsonString(), Token);
        primary.Overrides = services => services.Replace(ServiceDescriptor.Singleton(primaryKeys));

        AccountEmail orphanOne = new("orphan1@example.com");
        AccountEmail orphanTwo = new("orphan2@example.com");
        TravelReserveCoordinator primaryReserve = primary.Services.GetRequiredService<TravelReserveCoordinator>();

        await primary.ParkedProfileAsync(orphanOne.Value, "refresh-orphan-1", Token);
        string folderOne = Path.Combine(primary.ProfilesRoot, orphanOne.Value);
        string slotPairOne = Path.Combine(folderOne, FileSystemCredentialPairStore.FileName);
        string transitOne = primaryReserve.ReserveClaimedPath(_edgeMachine, folderOne);
        Directory.CreateDirectory(primaryReserve.ReserveMailboxPath(_edgeMachine));
        File.Move(slotPairOne, transitOne);

        int recovered = await primaryReserve.ReconcileReserveOrphansAsync(Token);
        recovered.ShouldBe(1);
        File.Exists(transitOne).ShouldBeFalse();
        File.Exists(slotPairOne).ShouldBeTrue();
        (await StagedImportCredentialPairStore.ReadFreshAsync(slotPairOne, Token))!.Fingerprint
            .ShouldBe(CredentialFiles.Pair("refresh-orphan-1").Fingerprint);

        await primary.ParkedProfileAsync(orphanTwo.Value, "refresh-orphan-2", Token);
        string folderTwo = Path.Combine(primary.ProfilesRoot, orphanTwo.Value);
        string slotPairTwo = Path.Combine(folderTwo, FileSystemCredentialPairStore.FileName);
        string transitTwo = primaryReserve.ReserveClaimedPath(_edgeMachine, folderTwo);
        File.Move(slotPairTwo, transitTwo);

        Result<TravelReserveCheckoutPayload, string> checkedOut = await primaryReserve.CheckoutAsync(orphanTwo, _edgeMachine, Token);
        checkedOut.IsSuccess.ShouldBeTrue(checkedOut.IsFailure ? checkedOut.Error : null);
        checkedOut.Value.Lease.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-orphan-2").Fingerprint);

        await HolderRecordFile.WriteAsync(
            folderOne,
            new HolderRecord(TravelReserveRules.ReserveSide, CredentialFiles.Pair("refresh-orphan-1").Fingerprint, primary.Clock.GetUtcNow(), _edgeMachine),
            Token);
        int clearedPreRename = await primaryReserve.ReconcileReserveOrphansAsync(Token);
        clearedPreRename.ShouldBe(1);
        (await HolderRecordFile.ReadAsync(folderOne, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task ConcurrentEdgeCheckoutsRejectOverlappingRequestWith409WithoutLeakingSecondCheckout()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = await CreatePrimaryAsync(primaryKeys, edgeKeys, maxSlots: 2);
        await primary.ParkedProfileAsync("r1@example.com", "refresh-concurrent-1", Token);
        await primary.ParkedProfileAsync("r2@example.com", "refresh-concurrent-2", Token);
        using HttpClient primaryClient = primary.CreateAnonymousClient();

        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        BlockingCheckoutTransport? transport = null;
        await using AppFactory edge = await CreateEdgeAsync(edgeKeys, primaryKeys, maxSlots: 1, services =>
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(sp =>
            {
                transport = new BlockingCheckoutTransport(
                    new DirectMeshHttpsTransport(
                        sp.GetRequiredService<IPeerCrypto>(),
                        primaryClient,
                        sp.GetRequiredService<RemotePeerRegistry>(),
                        sp.GetRequiredService<TimeProvider>()),
                    entered,
                    release);
                return transport;
            })));

        Func<HttpClient> createClient = edge.CreateMutatingClient;
        Task<HttpStatusCode> firstTask = PostCheckoutStatusAsync(createClient, "r1@example.com");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);

            HttpStatusCode overlappingStatus = await PostCheckoutStatusAsync(createClient, "r2@example.com");
            overlappingStatus.ShouldBe(HttpStatusCode.Conflict);
            transport!.CheckoutCalls.ShouldBe(1);
        }
        finally
        {
            release.TrySetResult();
            (await firstTask).ShouldBe(HttpStatusCode.OK);
        }

        (await HolderRecordFile.ReadAsync(Path.Combine(primary.ProfilesRoot, "r2@example.com"), Token)).ShouldBeNull();
        File.Exists(Path.Combine(primary.ProfilesRoot, "r2@example.com", FileSystemCredentialPairStore.FileName)).ShouldBeTrue();
    }

    private static async Task<HttpStatusCode> PostCheckoutStatusAsync(Func<HttpClient> createClient, string email)
    {
        using HttpClient client = createClient();
        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/checkout", UriKind.Relative),
            new { email },
            Token);
        return response.StatusCode;
    }

    [Fact]
    public async Task DroppedCheckinResponseRetrySucceedsViaDurableReceiptEvenAfterPrimaryMutatesSlot()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = await CreatePrimaryAsync(primaryKeys, edgeKeys, maxSlots: 2);
        await primary.ParkedProfileAsync("r1@example.com", "refresh-receipt-1", Token);
        using HttpClient primaryClient = primary.CreateAnonymousClient();

        DropCheckinOnceTransport? transport = null;
        await using AppFactory edge = await CreateEdgeAsync(edgeKeys, primaryKeys, maxSlots: 2, services =>
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(sp =>
            {
                transport = new DropCheckinOnceTransport(new DirectMeshHttpsTransport(
                    sp.GetRequiredService<IPeerCrypto>(),
                    primaryClient,
                    sp.GetRequiredService<RemotePeerRegistry>(),
                    sp.GetRequiredService<TimeProvider>()));
                return transport;
            })));

        using HttpClient edgeClient = edge.CreateMutatingClient();
        using HttpResponseMessage checkoutResponse = await edgeClient.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/checkout", UriKind.Relative),
            new { email = "r1@example.com" },
            Token);
        checkoutResponse.StatusCode.ShouldBe(HttpStatusCode.OK);

        transport!.DropNextCheckin = true;
        using HttpResponseMessage droppedCheckin = await edgeClient.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/checkin", UriKind.Relative),
            new { email = "r1@example.com" },
            Token);
        droppedCheckin.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);

        TravelReserveCoordinator primaryReserve = primary.Services.GetRequiredService<TravelReserveCoordinator>();
        File.Exists(primaryReserve.CheckinReceiptsPath).ShouldBeTrue();

        string primarySlotPair = Path.Combine(primary.ProfilesRoot, "r1@example.com", FileSystemCredentialPairStore.FileName);
        File.Delete(primarySlotPair);
        await CredentialFiles.WriteAsync(primary.LiveDirectory, "refresh-receipt-rotated-on-primary", Token);

        using HttpResponseMessage retryCheckin = await edgeClient.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/checkin", UriKind.Relative),
            new { email = "r1@example.com" },
            Token);
        retryCheckin.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject retryBody = (await retryCheckin.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        retryBody["checkedIn"]!.GetValue<bool>().ShouldBeTrue();
        retryBody["cleanedUp"]!.GetValue<bool>().ShouldBeTrue();

        TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();
        File.Exists(edgeReserve.LocalCheckinPairPath(new AccountEmail("r1@example.com"))).ShouldBeFalse();
        File.Exists(Path.Combine(edge.ProfilesRoot, "r1@example.com", TravelReserveCoordinator.EdgeLeaseFileName)).ShouldBeFalse();
    }

    [Fact]
    public async Task PartiallyCommittedPrimaryCheckinRecoversIdempotentlyOnRetry()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = await CreatePrimaryAsync(primaryKeys, edgeKeys, maxSlots: 2);
        await using AppFactory edge = await CreateEdgeAsync(edgeKeys, primaryKeys, maxSlots: 2, static _ => { });
        AccountEmail email = new("partial@example.com");
        await primary.ParkedProfileAsync(email.Value, "refresh-partial-initial", Token);

        TravelReserveCoordinator primaryReserve = primary.Services.GetRequiredService<TravelReserveCoordinator>();
        TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();

        TravelReserveCheckoutPayload checkedOut = (await primaryReserve.CheckoutAsync(email, _edgeMachine, Token)).Value;
        (await edgeReserve.StoreLocalReserveAsync(
            new EdgeReserveDeposit(email, _primaryMachine, checkedOut.SealedCredentials, checkedOut.Lease.Fingerprint, checkedOut.AccountBlock),
            Token)).IsSuccess.ShouldBeTrue();

        string edgeSlotFolder = Path.Combine(edge.ProfilesRoot, email.Value);
        await CredentialFiles.WriteAsync(edgeSlotFolder, "refresh-partial-rotated", Token);
        RefreshTokenFingerprint rotatedFp = CredentialFiles.Pair("refresh-partial-rotated").Fingerprint;

        EdgePreparedCheckin prepared = (await edgeReserve.PrepareLocalCheckinAsync(email, _primaryMachine, Token)).Value;
        prepared.Fingerprint.ShouldBe(rotatedFp);

        string primarySlotFolder = Path.Combine(primary.ProfilesRoot, email.Value);
        await CredentialFiles.WriteAsync(primarySlotFolder, "refresh-partial-rotated", Token);
        (await HolderRecordFile.ReadAsync(primarySlotFolder, Token)).ShouldNotBeNull();

        Result<RefreshTokenFingerprint, string> retried = await primaryReserve.CheckinAsync(
            new TravelReserveCheckinRequest(email, _edgeMachine, prepared.SealedCredentials, prepared.Fingerprint),
            Token);
        retried.IsSuccess.ShouldBeTrue(retried.IsFailure ? retried.Error : null);
        retried.Value.ShouldBe(rotatedFp);

        (await HolderRecordFile.ReadAsync(primarySlotFolder, Token)).ShouldBeNull();
        File.Exists(primaryReserve.ReserveClaimedPath(_edgeMachine, primarySlotFolder)).ShouldBeFalse();
        File.Exists(primaryReserve.CheckinReceiptsPath).ShouldBeTrue();
    }

    [Fact]
    public async Task PrepareLocalCheckinRefusesOrdinaryParkedAccountWithoutReserveLease()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory edge = await CreateEdgeAsync(edgeKeys, primaryKeys, maxSlots: 2, static _ => { });
        AccountEmail ordinary = new("ordinary@example.com");
        await edge.ParkedProfileAsync(ordinary.Value, "refresh-ordinary-parked", Token);

        TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();
        Result<EdgePreparedCheckin, string> missingLease = await edgeReserve.PrepareLocalCheckinAsync(ordinary, _primaryMachine, Token);
        missingLease.IsFailure.ShouldBeTrue();
        missingLease.Error.ShouldContain(TravelReserveCoordinator.EdgeLeaseFileName);

        string slotPairPath = Path.Combine(edge.ProfilesRoot, ordinary.Value, FileSystemCredentialPairStore.FileName);
        File.Exists(slotPairPath).ShouldBeTrue();
        File.Exists(edgeReserve.LocalCheckinPairPath(ordinary)).ShouldBeFalse();

        string leasePath = Path.Combine(edge.ProfilesRoot, ordinary.Value, TravelReserveCoordinator.EdgeLeaseFileName);
        await File.WriteAllTextAsync(leasePath, new JsonObject { ["primaryMachine"] = "other-primary-99" }.ToJsonString(), Token);

        Result<EdgePreparedCheckin, string> wrongPrimary = await edgeReserve.PrepareLocalCheckinAsync(ordinary, _primaryMachine, Token);
        wrongPrimary.IsFailure.ShouldBeTrue();
        wrongPrimary.Error.ShouldContain("different primary");
        File.Exists(slotPairPath).ShouldBeTrue();
        File.Exists(edgeReserve.LocalCheckinPairPath(ordinary)).ShouldBeFalse();
    }

    [Fact]
    public async Task SingleSlotLeasedPeerIsCappedAtOneTotalHeldSlotEvenWhenPrimaryAllowsMore()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = await CreatePrimaryAsync(primaryKeys, edgeKeys, maxSlots: 2);
        await primary.ParkedProfileAsync("s1@example.com", "refresh-scope-1", Token);
        await primary.ParkedProfileAsync("s2@example.com", "refresh-scope-2", Token);
        using HttpClient primaryClient = primary.CreateAnonymousClient();

        await using AppFactory edge = await CreateEdgeAsync(edgeKeys, primaryKeys, maxSlots: 2, services =>
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(sp => new DirectMeshHttpsTransport(
                sp.GetRequiredService<IPeerCrypto>(),
                primaryClient,
                sp.GetRequiredService<RemotePeerRegistry>(),
                sp.GetRequiredService<TimeProvider>()))));

        IPeerTransport edgeTransport = edge.Services.GetRequiredService<IPeerTransport>();
        TargetId primaryTarget = new(_primaryMachine, SideName.Windows);

        byte[] firstBody = System.Text.Encoding.UTF8.GetBytes(new JsonObject { ["email"] = "s1@example.com" }.ToJsonString());
        Result<PeerTransportResponse, string> firstCheckout = await edgeTransport.SendAsync(
            new PeerTransportRequest(primaryTarget, "POST /api/peer/v2/travel-reserve/checkout", firstBody, primary.Clock.GetUtcNow()),
            Token);
        firstCheckout.IsSuccess.ShouldBeTrue();
        firstCheckout.Value.StatusCode.ShouldBe(200);

        byte[] secondBody = System.Text.Encoding.UTF8.GetBytes(new JsonObject { ["email"] = "s2@example.com" }.ToJsonString());
        Result<PeerTransportResponse, string> secondCheckout = await edgeTransport.SendAsync(
            new PeerTransportRequest(primaryTarget, "POST /api/peer/v2/travel-reserve/checkout", secondBody, primary.Clock.GetUtcNow()),
            Token);
        secondCheckout.IsSuccess.ShouldBeTrue();
        secondCheckout.Value.StatusCode.ShouldBe(409);

        await HolderRecordFile.WriteAsync(
            Path.Combine(primary.ProfilesRoot, "s1@example.com"),
            new HolderRecord(SideName.Windows, CredentialFiles.Pair("refresh-scope-1").Fingerprint, primary.Clock.GetUtcNow(), _edgeMachine),
            Token);

        Result<PeerTransportResponse, string> blockedByLiveHold = await edgeTransport.SendAsync(
            new PeerTransportRequest(primaryTarget, "POST /api/peer/v2/travel-reserve/checkout", secondBody, primary.Clock.GetUtcNow()),
            Token);
        blockedByLiveHold.IsSuccess.ShouldBeTrue();
        blockedByLiveHold.Value.StatusCode.ShouldBe(409);
    }

    [Fact]
    public async Task PreRenameOrphanReserveLeaseDoesNotConsumeCapacityAndIsCleanedUpByReconciliation()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory edge = await CreateEdgeAsync(edgeKeys, primaryKeys, maxSlots: 1, static _ => { });
        TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();

        AccountEmail orphan = new("orphan-lease@example.com");
        string orphanFolder = Path.Combine(edge.ProfilesRoot, orphan.Value);
        Directory.CreateDirectory(orphanFolder);
        string leasePath = Path.Combine(orphanFolder, TravelReserveCoordinator.EdgeLeaseFileName);
        await File.WriteAllTextAsync(
            leasePath,
            new JsonObject { ["primaryMachine"] = _primaryMachine.Value }.ToJsonString(),
            Token);

        (await edgeReserve.CountLocalReserveSlotsAsync(Token)).ShouldBe(0);
        (await edgeReserve.ListLocalReserveSlotsAsync(Token)).ShouldBeEmpty();
        (await edgeReserve.CanAcceptLocalReserveSlotAsync(new AccountEmail("fresh@example.com"), Token)).IsSuccess.ShouldBeTrue();

        int cleaned = await edgeReserve.ReconcileReserveOrphansAsync(Token);
        cleaned.ShouldBe(1);
        File.Exists(leasePath).ShouldBeFalse();
    }

    [Fact]
    public async Task ConcurrentEdgeCheckinsRejectOverlappingRequestWith409WithoutOverlappingCleanup()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = await CreatePrimaryAsync(primaryKeys, edgeKeys, maxSlots: 2);
        await primary.ParkedProfileAsync("c1@example.com", "refresh-checkin-conc-1", Token);
        using HttpClient primaryClient = primary.CreateAnonymousClient();

        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        BlockingCheckinTransport? transport = null;
        await using AppFactory edge = await CreateEdgeAsync(edgeKeys, primaryKeys, maxSlots: 2, services =>
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(sp =>
            {
                transport = new BlockingCheckinTransport(
                    new DirectMeshHttpsTransport(
                        sp.GetRequiredService<IPeerCrypto>(),
                        primaryClient,
                        sp.GetRequiredService<RemotePeerRegistry>(),
                        sp.GetRequiredService<TimeProvider>()),
                    entered,
                    release);
                return transport;
            })));

        Func<HttpClient> createClient = edge.CreateMutatingClient;
        (await PostCheckoutStatusAsync(createClient, "c1@example.com")).ShouldBe(HttpStatusCode.OK);

        Task<HttpStatusCode> firstCheckin = PostCheckinStatusAsync(createClient, "c1@example.com");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);

            HttpStatusCode overlappingStatus = await PostCheckinStatusAsync(createClient, "c1@example.com");
            overlappingStatus.ShouldBe(HttpStatusCode.Conflict);
            transport!.CheckinCalls.ShouldBe(1);
        }
        finally
        {
            release.TrySetResult();
            (await firstCheckin).ShouldBe(HttpStatusCode.OK);
        }

        TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();
        File.Exists(edgeReserve.LocalCheckinPairPath(new AccountEmail("c1@example.com"))).ShouldBeFalse();
        (await HolderRecordFile.ReadAsync(Path.Combine(primary.ProfilesRoot, "c1@example.com"), Token)).ShouldBeNull();
    }

    [Fact]
    public async Task OpenSwitchJournalPreservesReserveLeaseAcrossOrphanReconciliation()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory edge = await CreateEdgeAsync(edgeKeys, primaryKeys, maxSlots: 2, static _ => { });
        TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();

        AccountEmail incoming = new("reserve-journal@example.com");
        string incomingFolder = Path.Combine(edge.ProfilesRoot, incoming.Value);
        Directory.CreateDirectory(incomingFolder);
        string leasePath = Path.Combine(incomingFolder, TravelReserveCoordinator.EdgeLeaseFileName);
        await File.WriteAllTextAsync(
            leasePath,
            new JsonObject { ["primaryMachine"] = _primaryMachine.Value }.ToJsonString(),
            Token);

        SwitchJournal journal = new(edge.AppData);
        await journal.WriteAsync(
            new SwitchJournalEntry(
                null,
                null,
                null,
                incoming,
                CredentialFiles.Pair("refresh-journal-incoming").Fingerprint,
                incomingFolder,
                SwitchStep.Unparked,
                edge.Clock.GetUtcNow()),
            Token);

        int cleanedWhileOpen = await edgeReserve.ReconcileReserveOrphansAsync(Token);
        cleanedWhileOpen.ShouldBe(0);
        File.Exists(leasePath).ShouldBeTrue();
    }

    [Theory]
    [InlineData("force-org")]
    [InlineData("unreadable")]
    public async Task SwitchLocalWithReserveRefusesWhenManagedLoginPolicyBlocksSwitching(string scenario)
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        string policyFile = Path.Combine(Path.GetTempPath(), "ccar-policy-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            string policyContent = scenario == "force-org"
                ? new JsonObject { ["forceLoginOrgUUID"] = "00000000-0000-0000-0000-000000000001" }.ToJsonString()
                : "{ not valid json";
            await File.WriteAllTextAsync(policyFile, policyContent, Token);

            ManagedLoginPolicyReader reader = new(policyFile, static () => null, static () => null);
            await using AppFactory edge = await CreateEdgeAsync(edgeKeys, primaryKeys, maxSlots: 2, services =>
                services.Replace(ServiceDescriptor.Singleton(reader)));

            AccountEmail target = new("policy-reserve@example.com");
            await edge.ParkedProfileAsync(target.Value, "refresh-policy-reserve", Token);
            await CredentialFiles.WriteAsync(edge.LiveDirectory, "refresh-policy-live", Token);
            await edge.WriteStateFileAsync("edge-live@example.com", Token);

            TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();
            Result<AccountEmail, string> result = await edgeReserve.SwitchLocalWithReserveAsync(target, Token);
            result.IsFailure.ShouldBeTrue();
            result.Error.ShouldContain("managed login policy");
        }
        finally
        {
            if (File.Exists(policyFile))
            {
                File.Delete(policyFile);
            }
        }
    }

    [Fact]
    public async Task SwitchLocalWithReserveRefusesWhileLoginOwnsIncomingOrOutgoingFolder()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        HashSet<string> activeLoginFolders = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        StubLoginSessionRunner logins = new(activeLoginFolders);
        await using AppFactory edge = await CreateEdgeAsync(edgeKeys, primaryKeys, maxSlots: 2, services =>
            services.Replace(ServiceDescriptor.Singleton<ILoginSessionRunner>(logins)));

        AccountEmail outgoing = new("edge-live@example.com");
        AccountEmail incoming = new("reserve-login@example.com");
        await CredentialFiles.WriteAsync(edge.LiveDirectory, "refresh-login-live", Token);
        await edge.WriteStateFileAsync(outgoing.Value, Token);
        await edge.ParkedProfileAsync(incoming.Value, "refresh-login-incoming", Token);

        string incomingFolder = Path.Combine(edge.ProfilesRoot, incoming.Value);
        string outgoingFolder = Path.Combine(edge.ProfilesRoot, outgoing.Value);
        TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();

        activeLoginFolders.Add(Path.GetFullPath(incomingFolder));
        Result<AccountEmail, string> blockedIncoming = await edgeReserve.SwitchLocalWithReserveAsync(incoming, Token);
        blockedIncoming.IsFailure.ShouldBeTrue();
        blockedIncoming.Error.ShouldContain("login session is running");

        activeLoginFolders.Clear();
        activeLoginFolders.Add(Path.GetFullPath(outgoingFolder));
        Result<AccountEmail, string> blockedOutgoing = await edgeReserve.SwitchLocalWithReserveAsync(incoming, Token);
        blockedOutgoing.IsFailure.ShouldBeTrue();
        blockedOutgoing.Error.ShouldContain("login session is running");

        CredentialPair? stillLive = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(edge.LiveDirectory, FileSystemCredentialPairStore.FileName), Token);
        stillLive!.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-login-live").Fingerprint);
    }

    [Fact]
    public async Task CheckoutRefusesWhileLoginOwnsSlotFolder()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        HashSet<string> activeLoginFolders = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        StubLoginSessionRunner logins = new(activeLoginFolders);
        await using AppFactory primary = await CreatePrimaryAsync(primaryKeys, edgeKeys, maxSlots: 2);
        primary.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(primaryKeys));
            services.Replace(ServiceDescriptor.Singleton<ILoginSessionRunner>(logins));
        };

        AccountEmail email = new("checkout-login@example.com");
        await primary.ParkedProfileAsync(email.Value, "refresh-checkout-login", Token);
        string slotFolder = Path.Combine(primary.ProfilesRoot, email.Value);
        activeLoginFolders.Add(Path.GetFullPath(slotFolder));

        TravelReserveCoordinator primaryReserve = primary.Services.GetRequiredService<TravelReserveCoordinator>();
        Result<TravelReserveCheckoutPayload, string> refused = await primaryReserve.CheckoutAsync(email, _edgeMachine, Token);
        refused.IsFailure.ShouldBeTrue();
        refused.Error.ShouldContain("login session is running");
        File.Exists(Path.Combine(slotFolder, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();
        (await HolderRecordFile.ReadAsync(slotFolder, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task PrepareLocalCheckinAndStoreRefuseWhileLoginOwnsSlotFolder()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        HashSet<string> activeLoginFolders = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        StubLoginSessionRunner logins = new(activeLoginFolders);
        await using AppFactory primary = await CreatePrimaryAsync(primaryKeys, edgeKeys, maxSlots: 2);
        await using AppFactory edge = await CreateEdgeAsync(edgeKeys, primaryKeys, maxSlots: 2, services =>
            services.Replace(ServiceDescriptor.Singleton<ILoginSessionRunner>(logins)));

        AccountEmail email = new("edge-login-guard@example.com");
        await primary.ParkedProfileAsync(email.Value, "refresh-edge-login-guard", Token);

        TravelReserveCoordinator primaryReserve = primary.Services.GetRequiredService<TravelReserveCoordinator>();
        TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();
        TravelReserveCheckoutPayload checkedOut = (await primaryReserve.CheckoutAsync(email, _edgeMachine, Token)).Value;
        EdgeReserveDeposit deposit = new(email, _primaryMachine, checkedOut.SealedCredentials, checkedOut.Lease.Fingerprint, checkedOut.AccountBlock);

        string edgeSlotFolder = Path.Combine(edge.ProfilesRoot, email.Value);
        activeLoginFolders.Add(Path.GetFullPath(edgeSlotFolder));

        Result<Unit, string> storeRefused = await edgeReserve.StoreLocalReserveAsync(deposit, Token);
        storeRefused.IsFailure.ShouldBeTrue();
        storeRefused.Error.ShouldContain("login session is running");
        File.Exists(Path.Combine(edgeSlotFolder, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();

        activeLoginFolders.Clear();
        (await edgeReserve.StoreLocalReserveAsync(deposit, Token)).IsSuccess.ShouldBeTrue();

        activeLoginFolders.Add(Path.GetFullPath(edgeSlotFolder));
        Result<EdgePreparedCheckin, string> prepareRefused = await edgeReserve.PrepareLocalCheckinAsync(email, _primaryMachine, Token);
        prepareRefused.IsFailure.ShouldBeTrue();
        prepareRefused.Error.ShouldContain("login session is running");
        File.Exists(Path.Combine(edgeSlotFolder, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();
        File.Exists(edgeReserve.LocalCheckinPairPath(email)).ShouldBeFalse();
    }

    [Fact]
    public async Task CheckoutRefusesWhileStrandedRefreshRecoveryExistsForSlot()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = await CreatePrimaryAsync(primaryKeys, edgeKeys, maxSlots: 2);
        AccountEmail email = new("stranded-checkout@example.com");
        await primary.ParkedProfileAsync(email.Value, "refresh-stranded-old", Token);
        string slotFolder = Path.Combine(primary.ProfilesRoot, email.Value);

        RecoveryFiles recovery = primary.Services.GetRequiredService<RecoveryFiles>();
        bool written = await recovery.WriteAsync(
            slotFolder,
            CredentialFiles.Pair("refresh-stranded-old").Fingerprint,
            CredentialFiles.Pair("refresh-stranded-new"),
            Token);
        written.ShouldBeTrue();

        TravelReserveCoordinator primaryReserve = primary.Services.GetRequiredService<TravelReserveCoordinator>();
        Result<TravelReserveCheckoutPayload, string> refused = await primaryReserve.CheckoutAsync(email, _edgeMachine, Token);
        refused.IsFailure.ShouldBeTrue();
        refused.Error.ShouldContain("stranded refresh recovery");
        File.Exists(Path.Combine(slotFolder, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();
        (await HolderRecordFile.ReadAsync(slotFolder, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task PrepareLocalCheckinRefusesWhileStrandedRefreshRecoveryExistsForSlot()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = await CreatePrimaryAsync(primaryKeys, edgeKeys, maxSlots: 2);
        await using AppFactory edge = await CreateEdgeAsync(edgeKeys, primaryKeys, maxSlots: 2, static _ => { });
        AccountEmail email = new("stranded-checkin@example.com");
        await primary.ParkedProfileAsync(email.Value, "refresh-stranded-checkin-old", Token);

        TravelReserveCoordinator primaryReserve = primary.Services.GetRequiredService<TravelReserveCoordinator>();
        TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();
        TravelReserveCheckoutPayload checkedOut = (await primaryReserve.CheckoutAsync(email, _edgeMachine, Token)).Value;
        (await edgeReserve.StoreLocalReserveAsync(
            new EdgeReserveDeposit(email, _primaryMachine, checkedOut.SealedCredentials, checkedOut.Lease.Fingerprint, checkedOut.AccountBlock),
            Token)).IsSuccess.ShouldBeTrue();

        string edgeSlotFolder = Path.Combine(edge.ProfilesRoot, email.Value);
        RecoveryFiles edgeRecovery = edge.Services.GetRequiredService<RecoveryFiles>();
        (await edgeRecovery.WriteAsync(
            edgeSlotFolder,
            checkedOut.Lease.Fingerprint,
            CredentialFiles.Pair("refresh-stranded-checkin-new"),
            Token)).ShouldBeTrue();

        Result<EdgePreparedCheckin, string> refused = await edgeReserve.PrepareLocalCheckinAsync(email, _primaryMachine, Token);
        refused.IsFailure.ShouldBeTrue();
        refused.Error.ShouldContain("stranded refresh recovery");
        File.Exists(Path.Combine(edgeSlotFolder, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();
        File.Exists(edgeReserve.LocalCheckinPairPath(email)).ShouldBeFalse();
    }

    [Fact]
    public async Task ProfileFolderStoreLoginResidueCleanupPreservesReserveLeaseFile()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory edge = await CreateEdgeAsync(edgeKeys, primaryKeys, maxSlots: 2, static _ => { });
        AccountEmail email = new("preserve-lease@example.com");
        await edge.ParkedProfileAsync(email.Value, "refresh-preserve-lease", Token);

        string folder = Path.Combine(edge.ProfilesRoot, email.Value);
        string leasePath = Path.Combine(folder, TravelReserveCoordinator.EdgeLeaseFileName);
        string residueFile = Path.Combine(folder, "login-residue.tmp");
        await File.WriteAllTextAsync(leasePath, new JsonObject { ["primaryMachine"] = _primaryMachine.Value }.ToJsonString(), Token);
        await File.WriteAllTextAsync(residueFile, "temp", Token);

        ProfileFolderStore profiles = edge.Services.GetRequiredService<ProfileFolderStore>();
        await profiles.PruneLoginResidueAsync(folder, Token);
        File.Exists(leasePath).ShouldBeTrue();
        File.Exists(residueFile).ShouldBeFalse();

        await File.WriteAllTextAsync(residueFile, "temp-2", Token);
        profiles.DiscardLoginResidue(folder);
        File.Exists(leasePath).ShouldBeTrue();
        File.Exists(residueFile).ShouldBeFalse();
    }

    private sealed class StubLoginSessionRunner(HashSet<string> activeFolders) : ILoginSessionRunner
    {
        public Task<Result<LoginSession, string>> StartAsync(AccountEmail email, string folderPath, CancellationToken cancellationToken) =>
            Task.FromResult(Result<LoginSession, string>.Failure("stub"));

        public Task<Result<LoginSession, string>> SubmitCodeAsync(LoginSessionId id, string code, CancellationToken cancellationToken) =>
            Task.FromResult(Result<LoginSession, string>.Failure("stub"));

        public LoginSession? Status(LoginSessionId id) => null;

        public bool IsRunningAgainst(string folderPath) =>
            activeFolders.Contains(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath)));
    }

    private static async Task<HttpStatusCode> PostCheckinStatusAsync(Func<HttpClient> createClient, string email)
    {
        using HttpClient client = createClient();
        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/checkin", UriKind.Relative),
            new { email },
            Token);
        return response.StatusCode;
    }

    private sealed class BlockingCheckinTransport(
        IPeerTransport inner,
        TaskCompletionSource entered,
        TaskCompletionSource release) : IPeerTransport
    {
        public PeerTransportKind Kind => inner.Kind;

        public int CheckinCalls { get; private set; }

        public async Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken)
        {
            if (request.Operation == "POST /api/peer/v2/travel-reserve/checkin")
            {
                CheckinCalls++;
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }

            return await inner.SendAsync(request, cancellationToken);
        }

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            inner.ProbeAsync(target, cancellationToken);
    }

    private static async Task<AppFactory> CreatePrimaryAsync(PeerKeyMaterial primaryKeys, PeerKeyMaterial edgeKeys, int maxSlots)
    {
        AppFactory primary = new(sharedStore: true);
        JsonObject config = JsonNode.Parse(await File.ReadAllTextAsync(primary.ConfigPath, Token))!.AsObject();
        config["machine"] = new JsonObject
        {
            ["id"] = _primaryMachine.Value,
            ["label"] = "desktop-01",
            ["role"] = "primary",
            ["travelReserve"] = new JsonObject { ["maxSlots"] = maxSlots },
        };
        config["remotePeers"] = new JsonArray(new JsonObject
        {
            ["machine"] = _edgeMachine.Value,
            ["label"] = _edgeMachine.Value,
            ["transport"] = "directMesh",
            ["baseUrl"] = "https://localhost/",
            ["pinnedPublicKey"] = edgeKeys.PublicBundle.ToPinnedString(),
            ["scope"] = "singleSlotLeased",
            ["sides"] = new JsonArray("windows", "wsl", "reserve"),
        });
        await File.WriteAllTextAsync(primary.ConfigPath, config.ToJsonString(), Token);
        primary.Overrides = services => services.Replace(ServiceDescriptor.Singleton(primaryKeys));
        return primary;
    }

    private static async Task<AppFactory> CreateEdgeAsync(
        PeerKeyMaterial edgeKeys,
        PeerKeyMaterial primaryKeys,
        int maxSlots,
        Action<IServiceCollection> configure)
    {
        AppFactory edge = new(sharedStore: true);
        JsonObject config = JsonNode.Parse(await File.ReadAllTextAsync(edge.ConfigPath, Token))!.AsObject();
        config["machine"] = new JsonObject
        {
            ["id"] = _edgeMachine.Value,
            ["label"] = "laptop-01",
            ["role"] = "edge",
            ["travelReserve"] = new JsonObject { ["maxSlots"] = maxSlots },
        };
        config["remotePeers"] = new JsonArray(new JsonObject
        {
            ["machine"] = _primaryMachine.Value,
            ["label"] = _primaryMachine.Value,
            ["transport"] = "directMesh",
            ["baseUrl"] = "https://localhost/",
            ["pinnedPublicKey"] = primaryKeys.PublicBundle.ToPinnedString(),
            ["scope"] = "fullOperator",
            ["sides"] = new JsonArray("windows", "wsl", "reserve"),
        });
        await File.WriteAllTextAsync(edge.ConfigPath, config.ToJsonString(), Token);
        edge.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(edgeKeys));
            configure(services);
        };
        return edge;
    }

    private sealed class BlockingCheckoutTransport(
        IPeerTransport inner,
        TaskCompletionSource entered,
        TaskCompletionSource release) : IPeerTransport
    {
        public PeerTransportKind Kind => inner.Kind;

        public int CheckoutCalls { get; private set; }

        public async Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken)
        {
            if (request.Operation == "POST /api/peer/v2/travel-reserve/checkout")
            {
                CheckoutCalls++;
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }

            return await inner.SendAsync(request, cancellationToken);
        }

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            inner.ProbeAsync(target, cancellationToken);
    }

    private sealed class DropCheckinOnceTransport(IPeerTransport inner) : IPeerTransport
    {
        public PeerTransportKind Kind => inner.Kind;

        public bool DropNextCheckin { get; set; }

        public async Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken)
        {
            Result<PeerTransportResponse, string> answer = await inner.SendAsync(request, cancellationToken);
            if (DropNextCheckin && request.Operation == "POST /api/peer/v2/travel-reserve/checkin")
            {
                DropNextCheckin = false;
                return Result<PeerTransportResponse, string>.Failure("simulated dropped HTTP 200");
            }

            return answer;
        }

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            inner.ProbeAsync(target, cancellationToken);
    }
}
