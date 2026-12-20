using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Fleet.Edge;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

public sealed class TravelReserveLifecycleTests
{
    private static readonly MachineId _primaryMachine = MachineId.Parse("desktop-01").Value;
    private static readonly MachineId _edgeMachine = MachineId.Parse("laptop-01").Value;
    private static readonly AccountEmail _liveAccount = new("live@example.com");
    private static readonly AccountEmail _reserveOne = new("reserve1@example.com");
    private static readonly AccountEmail _reserveTwo = new("reserve2@example.com");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FullTravelReserveLifecycleCheckoutOfflineSwitchRotateAndCheckin()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = CreateNode(primaryKeys, edgeKeys, new MachineConfiguration(_primaryMachine, "desktop-01", MachineRole.Primary, null, new TravelReserveConfiguration(1)), _edgeMachine);
        await using AppFactory edge = CreateNode(edgeKeys, primaryKeys, new MachineConfiguration(_edgeMachine, "laptop-01", MachineRole.Edge, null, new TravelReserveConfiguration(1)), _primaryMachine);

        await CredentialFiles.WriteAsync(primary.LiveDirectory, "refresh-primary-live", Token);
        await primary.WriteStateFileAsync(_liveAccount.Value, Token);
        await primary.ParkedProfileAsync(_reserveOne.Value, "refresh-r1-initial", Token);
        await primary.ParkedProfileAsync(_reserveTwo.Value, "refresh-r2-initial", Token);

        await CredentialFiles.WriteAsync(edge.LiveDirectory, "refresh-edge-live", Token);
        await edge.WriteStateFileAsync("edge-live@example.com", Token);

        TravelReserveCoordinator primaryReserve = primary.Services.GetRequiredService<TravelReserveCoordinator>();
        TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();

        Result<TravelReserveCheckoutPayload, string> liveRefused = await primaryReserve.CheckoutAsync(_liveAccount, _edgeMachine, Token);
        liveRefused.IsFailure.ShouldBeTrue();

        Result<TravelReserveCheckoutPayload, string> checkedOut = await primaryReserve.CheckoutAsync(_reserveOne, _edgeMachine, Token);
        checkedOut.IsSuccess.ShouldBeTrue(checkedOut.IsFailure ? checkedOut.Error : null);
        checkedOut.Value.Lease.HolderMachine.ShouldBe(_edgeMachine);

        Result<TravelReserveCheckoutPayload, string> fullRefused = await primaryReserve.CheckoutAsync(_reserveTwo, _edgeMachine, Token);
        fullRefused.IsFailure.ShouldBeTrue();
        fullRefused.Error.ShouldContain("full");

        HolderRecord? holder = await HolderRecordFile.ReadAsync(Path.Combine(primary.ProfilesRoot, _reserveOne.Value), Token);
        holder.ShouldNotBeNull();
        holder.Side.ShouldBe(TravelReserveRules.ReserveSide);
        holder.Machine.ShouldBe(_edgeMachine);
        File.Exists(Path.Combine(primary.ProfilesRoot, _reserveOne.Value, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();

        Result<Unit, string> stored = await edgeReserve.StoreLocalReserveAsync(
            new EdgeReserveDeposit(
                _reserveOne,
                _primaryMachine,
                checkedOut.Value.SealedCredentials,
                checkedOut.Value.Lease.Fingerprint,
                checkedOut.Value.AccountBlock),
            Token);
        stored.IsSuccess.ShouldBeTrue(stored.IsFailure ? stored.Error : null);
        (await primaryReserve.AcknowledgeCheckoutAsync(_reserveOne, _edgeMachine, Token)).IsSuccess.ShouldBeTrue();
        File.Exists(primaryReserve.ReserveClaimedPath(_edgeMachine, Path.Combine(primary.ProfilesRoot, _reserveOne.Value))).ShouldBeFalse();

        QuotaRefresh primaryRefresh = primary.Services.GetRequiredService<QuotaRefresh>();
        await primaryRefresh.RunAsync(RefreshRequest.One(_reserveOne), Token);
        primary.Outbound.Requests.ShouldBeEmpty();

        Result<AccountEmail, string> switchedIn = await edgeReserve.SwitchLocalWithReserveAsync(_reserveOne, Token);
        switchedIn.IsSuccess.ShouldBeTrue(switchedIn.IsFailure ? switchedIn.Error : null);
        JsonNode.Parse(await File.ReadAllTextAsync(edge.StateFilePath, Token))!["hasCompletedOnboarding"]!.GetValue<bool>().ShouldBeTrue();

        await CredentialFiles.WriteAsync(edge.LiveDirectory, "refresh-r1-rotated-offline", Token);
        RefreshTokenFingerprint rotatedFingerprint = CredentialFiles.Pair("refresh-r1-rotated-offline").Fingerprint;

        Result<AccountEmail, string> switchedBack = await edgeReserve.SwitchLocalWithReserveAsync(new AccountEmail("edge-live@example.com"), Token);
        switchedBack.IsSuccess.ShouldBeTrue(switchedBack.IsFailure ? switchedBack.Error : null);

        Result<EdgePreparedCheckin, string> prepared = await edgeReserve.PrepareLocalCheckinAsync(_reserveOne, _primaryMachine, Token);
        prepared.IsSuccess.ShouldBeTrue(prepared.IsFailure ? prepared.Error : null);
        prepared.Value.Fingerprint.ShouldBe(rotatedFingerprint);

        Result<RefreshTokenFingerprint, string> checkedIn = await primaryReserve.CheckinAsync(
            new TravelReserveCheckinRequest(_reserveOne, _edgeMachine, prepared.Value.SealedCredentials, prepared.Value.Fingerprint),
            Token);
        checkedIn.IsSuccess.ShouldBeTrue(checkedIn.IsFailure ? checkedIn.Error : null);
        checkedIn.Value.ShouldBe(rotatedFingerprint);

        (await edgeReserve.CompleteLocalCheckinCleanupAsync(_reserveOne, rotatedFingerprint, Token)).IsSuccess.ShouldBeTrue();

        File.Exists(Path.Combine(edge.ProfilesRoot, _reserveOne.Value, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();
        (await HolderRecordFile.ReadAsync(Path.Combine(primary.ProfilesRoot, _reserveOne.Value), Token)).ShouldBeNull();
        CredentialPair? parkedRotated = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(primary.ProfilesRoot, _reserveOne.Value, FileSystemCredentialPairStore.FileName), Token);
        parkedRotated!.Fingerprint.ShouldBe(rotatedFingerprint);
    }

    [Fact]
    public async Task CheckinRefusesSupersededForeignFamilyAndTamperedPayload()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = CreateNode(primaryKeys, edgeKeys, new MachineConfiguration(_primaryMachine, "desktop-01", MachineRole.Primary, null, new TravelReserveConfiguration(2)), _edgeMachine);
        await using AppFactory edge = CreateNode(edgeKeys, primaryKeys, new MachineConfiguration(_edgeMachine, "laptop-01", MachineRole.Edge, null, new TravelReserveConfiguration(2)), _primaryMachine);
        await primary.ParkedProfileAsync(_reserveOne.Value, "refresh-r1", Token);

        TravelReserveCoordinator primaryReserve = primary.Services.GetRequiredService<TravelReserveCoordinator>();
        TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();

        TravelReserveCheckoutPayload checkedOut = (await primaryReserve.CheckoutAsync(_reserveOne, _edgeMachine, Token)).Value;
        (await edgeReserve.StoreLocalReserveAsync(
            new EdgeReserveDeposit(_reserveOne, _primaryMachine, checkedOut.SealedCredentials, checkedOut.Lease.Fingerprint, checkedOut.AccountBlock),
            Token)).IsSuccess.ShouldBeTrue();
        EdgePreparedCheckin prepared = (await edgeReserve.PrepareLocalCheckinAsync(_reserveOne, _primaryMachine, Token)).Value;

        byte[] tamperedTag = prepared.SealedCredentials.Tag.ToArray();
        tamperedTag[0] ^= 0xFF;
        Result<RefreshTokenFingerprint, string> tamperedResult = await primaryReserve.CheckinAsync(
            new TravelReserveCheckinRequest(_reserveOne, _edgeMachine, prepared.SealedCredentials with { Tag = tamperedTag }, prepared.Fingerprint),
            Token);
        tamperedResult.IsFailure.ShouldBeTrue();

        string primarySlot = Path.Combine(primary.ProfilesRoot, _reserveOne.Value);
        await SupersededFamilyFile.WriteAsync(primarySlot, checkedOut.Lease.ToHolderRecord(), Token);

        Result<RefreshTokenFingerprint, string> supersededResult = await primaryReserve.CheckinAsync(
            new TravelReserveCheckinRequest(_reserveOne, _edgeMachine, prepared.SealedCredentials, prepared.Fingerprint),
            Token);
        supersededResult.IsFailure.ShouldBeTrue();
        supersededResult.Error.ShouldContain("ForeignFamily");
    }

    [Fact]
    public async Task DisabledTravelReserveMaxSlotsZeroRefusesCheckout()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = CreateNode(primaryKeys, edgeKeys, new MachineConfiguration(_primaryMachine, "desktop-01", MachineRole.Primary, null, new TravelReserveConfiguration(0)), _edgeMachine);
        await primary.ParkedProfileAsync(_reserveOne.Value, "refresh-r1", Token);
        TravelReserveCoordinator primaryReserve = primary.Services.GetRequiredService<TravelReserveCoordinator>();

        Result<TravelReserveCheckoutPayload, string> refused = await primaryReserve.CheckoutAsync(_reserveOne, _edgeMachine, Token);
        refused.IsFailure.ShouldBeTrue();
        refused.Error.ShouldContain("disabled");
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(2, true)]
    [InlineData(16, true)]
    [InlineData(17, false)]
    public void ConfigurationValidatorEnforcesTravelReserveMaxSlotsBounds(int maxSlots, bool expectedValid)
    {
        string home = Path.Combine(Path.GetTempPath(), "ccar-tr-val-" + Guid.NewGuid().ToString("N"));
        ClaudeCodeAccountRotationConfiguration baseConfig = ConfigurationDefaults.ForUser(home, Path.Combine(home, "appdata"), null) with
        {
            Machine = new MachineConfiguration(_primaryMachine, "Desktop", MachineRole.Primary, null, new TravelReserveConfiguration(maxSlots)),
        };

        Result<Unit, string> verdict = ConfigurationValidator.Validate(baseConfig, home, static _ => "vol-1", static _ => null);

        verdict.IsSuccess.ShouldBe(expectedValid);
    }

    [Fact]
    public async Task PeerV2TravelReserveRoutesEnforceSignedPeerIdentityAndRejectReadOnlyScope()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();
        using var observerKeys = PeerKeyMaterial.Generate();
        MachineId observerMachine = MachineId.Parse("observer-01").Value;

        await using AppFactory primary = CreatePrimaryWithPeers(
            primaryKeys,
            [(_edgeMachine, edgeKeys, "singleSlotLeased"), (observerMachine, observerKeys, "readOnlyTelemetry")]);
        await primary.ParkedProfileAsync(_reserveOne.Value, "refresh-r1-mesh", Token);

        await using AppFactory edge = CreateNode(
            edgeKeys,
            primaryKeys,
            new MachineConfiguration(_edgeMachine, "laptop-01", MachineRole.Edge, null, new TravelReserveConfiguration(2)),
            _primaryMachine);
        await using AppFactory observer = CreateNode(
            observerKeys,
            primaryKeys,
            new MachineConfiguration(observerMachine, "observer-01", MachineRole.Edge, null, new TravelReserveConfiguration(2)),
            _primaryMachine);

        using HttpClient primaryClient = primary.CreateAnonymousClient();
        DirectMeshHttpsTransport observerTransport = CreateTransport(observer, primaryClient);
        DirectMeshHttpsTransport edgeTransport = CreateTransport(edge, primaryClient);
        TargetId primaryTarget = new(_primaryMachine, SideName.Windows);

        byte[] spoofedCheckoutBody = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["email"] = _reserveOne.Value,
            ["machine"] = "spoofed-99",
        }.ToJsonString());

        Result<PeerTransportResponse, string> readOnlyResult = await observerTransport.SendAsync(
            new PeerTransportRequest(primaryTarget, "POST /api/peer/v2/travel-reserve/checkout", spoofedCheckoutBody, TimeProvider.System.GetUtcNow()),
            Token);
        readOnlyResult.IsSuccess.ShouldBeTrue(readOnlyResult.IsFailure ? readOnlyResult.Error : null);
        readOnlyResult.Value.StatusCode.ShouldBe(403);

        Result<PeerTransportResponse, string> checkoutResult = await edgeTransport.SendAsync(
            new PeerTransportRequest(primaryTarget, "POST /api/peer/v2/travel-reserve/checkout", spoofedCheckoutBody, TimeProvider.System.GetUtcNow()),
            Token);
        checkoutResult.IsSuccess.ShouldBeTrue(checkoutResult.IsFailure ? checkoutResult.Error : null);
        checkoutResult.Value.StatusCode.ShouldBe(200);
        JsonObject checkoutJson = JsonNode.Parse(checkoutResult.Value.Payload.Span)!.AsObject();
        checkoutJson["holderMachine"]!.GetValue<string>().ShouldBe(_edgeMachine.Value);

        HolderRecord? holder = await HolderRecordFile.ReadAsync(Path.Combine(primary.ProfilesRoot, _reserveOne.Value), Token);
        holder.ShouldNotBeNull();
        holder.Machine.ShouldBe(_edgeMachine);

        Result<PeerTransportResponse, string> slotsResult = await edgeTransport.SendAsync(
            new PeerTransportRequest(primaryTarget, "GET /api/peer/v2/travel-reserve/slots", ReadOnlyMemory<byte>.Empty, TimeProvider.System.GetUtcNow()),
            Token);
        slotsResult.IsSuccess.ShouldBeTrue();
        slotsResult.Value.StatusCode.ShouldBe(200);
        JsonObject slotsJson = JsonNode.Parse(slotsResult.Value.Payload.Span)!.AsObject();
        slotsJson["slots"]![0]!["holderMachine"]!.GetValue<string>().ShouldBe(_edgeMachine.Value);

        PeerV2Protocol.SealedPayloadWire sealedWire = JsonSerializer.Deserialize<PeerV2Protocol.SealedPayloadWire>(
            checkoutJson["sealedCredentials"]!.ToJsonString(), PeerV2Protocol.JsonOptions)!;
        SealedPeerPayload sealedPayload = PeerV2Protocol.FromWire(sealedWire).Value;
        RefreshTokenFingerprint fp = new(checkoutJson["fingerprint"]!.GetValue<string>());

        TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();
        (await edgeReserve.StoreLocalReserveAsync(
            new EdgeReserveDeposit(_reserveOne, _primaryMachine, sealedPayload, fp),
            Token)).IsSuccess.ShouldBeTrue();

        byte[] ackBody = Encoding.UTF8.GetBytes(new JsonObject { ["email"] = _reserveOne.Value }.ToJsonString());
        Result<PeerTransportResponse, string> ackResult = await edgeTransport.SendAsync(
            new PeerTransportRequest(primaryTarget, "POST /api/peer/v2/travel-reserve/checkout/ack", ackBody, TimeProvider.System.GetUtcNow()),
            Token);
        ackResult.IsSuccess.ShouldBeTrue();
        ackResult.Value.StatusCode.ShouldBe(200);

        EdgePreparedCheckin prepared = (await edgeReserve.PrepareLocalCheckinAsync(_reserveOne, _primaryMachine, Token)).Value;
        PeerV2Protocol.SealedPayloadWire returnWire = PeerV2Protocol.ToWire(prepared.SealedCredentials);
        byte[] checkinBody = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["email"] = _reserveOne.Value,
            ["machine"] = "spoofed-99",
            ["fingerprint"] = prepared.Fingerprint.Sha256Hex,
            ["sealedReturn"] = new JsonObject
            {
                ["keyId"] = returnWire.KeyId,
                ["nonce"] = returnWire.Nonce,
                ["ciphertext"] = returnWire.Ciphertext,
                ["tag"] = returnWire.Tag,
            },
        }.ToJsonString());

        Result<PeerTransportResponse, string> checkinResult = await edgeTransport.SendAsync(
            new PeerTransportRequest(primaryTarget, "POST /api/peer/v2/travel-reserve/checkin", checkinBody, TimeProvider.System.GetUtcNow()),
            Token);
        checkinResult.IsSuccess.ShouldBeTrue();
        checkinResult.Value.StatusCode.ShouldBe(200);
        (await HolderRecordFile.ReadAsync(Path.Combine(primary.ProfilesRoot, _reserveOne.Value), Token)).ShouldBeNull();
    }

    [Fact]
    public async Task SwitchLocalWithReserveRefusesUnverifiedLiveIdentityOccupiedOutgoingSlotAndSharedFingerprint()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory edge = CreateNode(
            edgeKeys,
            primaryKeys,
            new MachineConfiguration(_edgeMachine, "laptop-01", MachineRole.Edge, null, new TravelReserveConfiguration(2)),
            _primaryMachine);
        TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();

        await edge.ParkedProfileAsync(_reserveOne.Value, "refresh-reserve-1", Token);
        await CredentialFiles.WriteAsync(edge.LiveDirectory, "refresh-live-unverified", Token);

        Result<AccountEmail, string> unverified = await edgeReserve.SwitchLocalWithReserveAsync(_reserveOne, Token);
        unverified.IsFailure.ShouldBeTrue();
        unverified.Error.ShouldContain("unverified");

        await edge.WriteStateFileAsync("edge-live@example.com", Token);
        await edge.ParkedProfileAsync("edge-live@example.com", "refresh-already-parked", Token);

        Result<AccountEmail, string> occupied = await edgeReserve.SwitchLocalWithReserveAsync(_reserveOne, Token);
        occupied.IsFailure.ShouldBeTrue();
        occupied.Error.ShouldContain("already holds");

        File.Delete(Path.Combine(edge.ProfilesRoot, "edge-live@example.com", FileSystemCredentialPairStore.FileName));
        await CredentialFiles.WriteAsync(edge.LiveDirectory, "refresh-reserve-1", Token);

        Result<AccountEmail, string> shared = await edgeReserve.SwitchLocalWithReserveAsync(_reserveOne, Token);
        shared.IsFailure.ShouldBeTrue();
        shared.Error.ShouldContain("shares the live refresh token");
    }

    [Fact]
    public async Task StoreLocalReserveRefusesAlreadyLiveAccountAndOccupiedLocalSlot()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = CreateNode(primaryKeys, edgeKeys, new MachineConfiguration(_primaryMachine, "desktop-01", MachineRole.Primary, null, new TravelReserveConfiguration(2)), _edgeMachine);
        await using AppFactory edge = CreateNode(edgeKeys, primaryKeys, new MachineConfiguration(_edgeMachine, "laptop-01", MachineRole.Edge, null, new TravelReserveConfiguration(2)), _primaryMachine);
        await primary.ParkedProfileAsync(_reserveOne.Value, "refresh-r1-deposit", Token);

        TravelReserveCoordinator primaryReserve = primary.Services.GetRequiredService<TravelReserveCoordinator>();
        TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();

        TravelReserveCheckoutPayload checkedOut = (await primaryReserve.CheckoutAsync(_reserveOne, _edgeMachine, Token)).Value;
        EdgeReserveDeposit deposit = new(_reserveOne, _primaryMachine, checkedOut.SealedCredentials, checkedOut.Lease.Fingerprint, checkedOut.AccountBlock);

        await edge.WriteStateFileAsync(_reserveOne.Value, Token);
        Result<Unit, string> liveRefused = await edgeReserve.StoreLocalReserveAsync(deposit, Token);
        liveRefused.IsFailure.ShouldBeTrue();
        liveRefused.Error.ShouldContain("already live");

        await edge.WriteStateFileAsync("other-live@example.com", Token);
        await edge.ParkedProfileAsync(_reserveOne.Value, "refresh-existing-local", Token);
        Result<Unit, string> occupiedRefused = await edgeReserve.StoreLocalReserveAsync(deposit, Token);
        occupiedRefused.IsFailure.ShouldBeTrue();
        occupiedRefused.Error.ShouldContain("already holds");

        CredentialPair? existing = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(edge.ProfilesRoot, _reserveOne.Value, FileSystemCredentialPairStore.FileName), Token);
        existing!.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-existing-local").Fingerprint);
    }

    [Fact]
    public async Task AcknowledgeCheckoutRefusesWrongMachineAndBusyMutationGateWithoutThrowing()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = CreateNode(primaryKeys, edgeKeys, new MachineConfiguration(_primaryMachine, "desktop-01", MachineRole.Primary, null, new TravelReserveConfiguration(2)), _edgeMachine);
        await primary.ParkedProfileAsync(_reserveOne.Value, "refresh-r1-ack", Token);
        TravelReserveCoordinator primaryReserve = primary.Services.GetRequiredService<TravelReserveCoordinator>();

        (await primaryReserve.CheckoutAsync(_reserveOne, _edgeMachine, Token)).IsSuccess.ShouldBeTrue();

        Result<Unit, string> wrongMachine = await primaryReserve.AcknowledgeCheckoutAsync(
            _reserveOne,
            MachineId.Parse("other-01").Value,
            Token);
        wrongMachine.IsFailure.ShouldBeTrue();
        File.Exists(primaryReserve.ReserveClaimedPath(_edgeMachine, Path.Combine(primary.ProfilesRoot, _reserveOne.Value))).ShouldBeTrue();

        CredentialMutationGate gate = primary.Services.GetRequiredService<CredentialMutationGate>();
        using IDisposable heldPermit = await gate.AcquireAsync(TimeSpan.FromSeconds(1), Token);
        SwitchOptions shortOptions = primary.Services.GetRequiredService<SwitchOptions>() with
        {
            MutationGateTimeout = TimeSpan.FromMilliseconds(25),
        };
        TravelReserveCoordinator shortTimeoutReserve = new(
            primary.Services.GetRequiredService<IPeerCrypto>(),
            new TravelReserveStorage(
                primary.Services.GetRequiredService<FileSystemCredentialPairStore>(),
                primary.Services.GetRequiredService<ProfileFolderStore>(),
                primary.Services.GetRequiredService<ClaudeStateFile>(),
                gate,
                shortOptions),
            primary.Services.GetRequiredService<ClaudeCodeAccountRotationConfiguration>(),
            primary.Services.GetRequiredService<TimeProvider>());

        Result<Unit, string> busyResult = await shortTimeoutReserve.AcknowledgeCheckoutAsync(_reserveOne, _edgeMachine, Token);
        busyResult.IsFailure.ShouldBeTrue();
        busyResult.Error.ShouldContain("in progress");
    }

    [Fact]
    public async Task CheckoutIdempotentlyResealsUnacknowledgedTransitPairForSameHolderAndRefusesOtherMachine()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();
        using var otherKeys = PeerKeyMaterial.Generate();
        MachineId otherMachine = MachineId.Parse("other-02").Value;

        await using AppFactory primary = CreatePrimaryWithPeers(
            primaryKeys,
            [(_edgeMachine, edgeKeys, "singleSlotLeased"), (otherMachine, otherKeys, "singleSlotLeased")]);
        await using AppFactory edge = CreateNode(
            edgeKeys,
            primaryKeys,
            new MachineConfiguration(_edgeMachine, "laptop-01", MachineRole.Edge, null, new TravelReserveConfiguration(2)),
            _primaryMachine);
        await primary.ParkedProfileAsync(_reserveOne.Value, "refresh-r1-idempotent", Token);

        TravelReserveCoordinator primaryReserve = primary.Services.GetRequiredService<TravelReserveCoordinator>();
        TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();

        Result<TravelReserveCheckoutPayload, string> first = await primaryReserve.CheckoutAsync(_reserveOne, _edgeMachine, Token);
        first.IsSuccess.ShouldBeTrue(first.IsFailure ? first.Error : null);

        Result<TravelReserveCheckoutPayload, string> otherRefused = await primaryReserve.CheckoutAsync(_reserveOne, otherMachine, Token);
        otherRefused.IsFailure.ShouldBeTrue();

        Result<TravelReserveCheckoutPayload, string> retry = await primaryReserve.CheckoutAsync(_reserveOne, _edgeMachine, Token);
        retry.IsSuccess.ShouldBeTrue(retry.IsFailure ? retry.Error : null);
        retry.Value.Lease.Fingerprint.ShouldBe(first.Value.Lease.Fingerprint);
        retry.Value.Lease.CheckedOutAt.ShouldBe(first.Value.Lease.CheckedOutAt);
        retry.Value.SealedCredentials.Nonce.ToArray().ShouldNotBe(first.Value.SealedCredentials.Nonce.ToArray());

        Result<Unit, string> stored = await edgeReserve.StoreLocalReserveAsync(
            new EdgeReserveDeposit(_reserveOne, _primaryMachine, retry.Value.SealedCredentials, retry.Value.Lease.Fingerprint, retry.Value.AccountBlock),
            Token);
        stored.IsSuccess.ShouldBeTrue(stored.IsFailure ? stored.Error : null);
    }

    [Fact]
    public async Task EdgeTravelReserveHttpEndpointsOrchestrateCheckoutOfflineSwitchAndCheckinEndToEnd()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = CreatePrimaryWithPeers(
            primaryKeys,
            [(_edgeMachine, edgeKeys, "singleSlotLeased")]);
        await primary.ParkedProfileAsync(_reserveOne.Value, "refresh-r1-e2e", Token);
        using HttpClient primaryClient = primary.CreateAnonymousClient();

        ToggleableMeshTransport? link = null;
        await using AppFactory edge = new(sharedStore: true);
        ConfigureEdgeWithPrimary(edge.ConfigPath, primaryKeys);
        edge.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(edgeKeys));
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(sp =>
            {
                link = new ToggleableMeshTransport(new DirectMeshHttpsTransport(
                    sp.GetRequiredService<IPeerCrypto>(),
                    primaryClient,
                    sp.GetRequiredService<RemotePeerRegistry>(),
                    sp.GetRequiredService<TimeProvider>()));
                return link;
            }));
        };
        await CredentialFiles.WriteAsync(edge.LiveDirectory, "refresh-edge-live-e2e", Token);
        await edge.WriteStateFileAsync("edge-live@example.com", Token);

        using HttpClient edgeClient = edge.CreateMutatingClient();

        using HttpResponseMessage checkoutResponse = await edgeClient.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/checkout", UriKind.Relative),
            new { email = _reserveOne.Value },
            Token);
        checkoutResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject checkoutBody = (await checkoutResponse.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        checkoutBody["acknowledged"]!.GetValue<bool>().ShouldBeTrue();

        JsonObject slotsBody = (await edgeClient.GetFromJsonAsync<JsonObject>(
            new Uri("/api/edge/travel-reserve/slots", UriKind.Relative),
            Token))!;
        slotsBody["slots"]!.AsArray().Select(static node => node!.GetValue<string>()).ShouldContain(_reserveOne.Value);

        link!.Offline = true;

        using HttpResponseMessage switchInResponse = await edgeClient.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/switch", UriKind.Relative),
            new { email = _reserveOne.Value },
            Token);
        switchInResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonNode.Parse(await File.ReadAllTextAsync(edge.StateFilePath, Token))!["hasCompletedOnboarding"]!.GetValue<bool>().ShouldBeTrue();

        await CredentialFiles.WriteAsync(edge.LiveDirectory, "refresh-r1-rotated-e2e", Token);
        RefreshTokenFingerprint rotatedFingerprint = CredentialFiles.Pair("refresh-r1-rotated-e2e").Fingerprint;

        using HttpResponseMessage switchBackResponse = await edgeClient.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/switch", UriKind.Relative),
            new { email = "edge-live@example.com" },
            Token);
        switchBackResponse.StatusCode.ShouldBe(HttpStatusCode.OK);

        link.Offline = false;

        using HttpResponseMessage checkinResponse = await edgeClient.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/checkin", UriKind.Relative),
            new { email = _reserveOne.Value },
            Token);
        checkinResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject checkinBody = (await checkinResponse.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        checkinBody["checkedIn"]!.GetValue<bool>().ShouldBeTrue();
        checkinBody["cleanedUp"]!.GetValue<bool>().ShouldBeTrue();
        checkinBody["fingerprint"]!.GetValue<string>().ShouldBe(rotatedFingerprint.Sha256Hex);

        File.Exists(Path.Combine(edge.ProfilesRoot, _reserveOne.Value, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();
        File.Exists(Path.Combine(edge.ProfilesRoot, _reserveOne.Value, TravelReserveCoordinator.EdgeLeaseFileName)).ShouldBeFalse();
        (await HolderRecordFile.ReadAsync(Path.Combine(primary.ProfilesRoot, _reserveOne.Value), Token)).ShouldBeNull();
        CredentialPair? parked = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(primary.ProfilesRoot, _reserveOne.Value, FileSystemCredentialPairStore.FileName), Token);
        parked!.Fingerprint.ShouldBe(rotatedFingerprint);
    }

    [Fact]
    public async Task SwitchLocalWithReserveUpdatesLiveOwnerRecordToIncomingAccount()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory edge = CreateNode(
            edgeKeys,
            primaryKeys,
            new MachineConfiguration(_edgeMachine, "laptop-01", MachineRole.Edge, null, new TravelReserveConfiguration(2)),
            _primaryMachine);
        await CredentialFiles.WriteAsync(edge.LiveDirectory, "refresh-edge-outgoing", Token);
        await edge.WriteStateFileAsync("edge-live@example.com", Token);
        await edge.ParkedProfileAsync(_reserveOne.Value, "refresh-reserve-incoming", Token);

        LiveOwnerRecord ownerFile = new(edge.AppData, edge.Clock, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        await ownerFile.WriteAsync(
            CredentialFiles.Pair("refresh-edge-outgoing").Fingerprint,
            new AccountEmail("edge-live@example.com"),
            OAuthAccountBlock.FromJson(AppFactory.AccountJson("edge-live@example.com")),
            Token);

        TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();
        Result<AccountEmail, string> switched = await edgeReserve.SwitchLocalWithReserveAsync(_reserveOne, Token);
        switched.IsSuccess.ShouldBeTrue(switched.IsFailure ? switched.Error : null);

        string ownerPath = LiveOwnerRecord.PathUnder(edge.AppData);
        File.Exists(ownerPath).ShouldBeTrue();
        JsonObject ownerJson = JsonNode.Parse(await File.ReadAllTextAsync(ownerPath, Token))!.AsObject();
        ownerJson["email"]!.GetValue<string>().ShouldBe(_reserveOne.Value);
        ownerJson["fingerprint"]!.GetValue<string>().ShouldBe(CredentialFiles.Pair("refresh-reserve-incoming").Fingerprint.Sha256Hex);
        ownerJson["at"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task PreparedCheckinBlocksLocalSwitchUntilAbortedOrCleanedUp()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = CreateNode(primaryKeys, edgeKeys, new MachineConfiguration(_primaryMachine, "desktop-01", MachineRole.Primary, null, new TravelReserveConfiguration(2)), _edgeMachine);
        await using AppFactory edge = CreateNode(edgeKeys, primaryKeys, new MachineConfiguration(_edgeMachine, "laptop-01", MachineRole.Edge, null, new TravelReserveConfiguration(2)), _primaryMachine);
        await primary.ParkedProfileAsync(_reserveOne.Value, "refresh-r1-staged", Token);
        await CredentialFiles.WriteAsync(edge.LiveDirectory, "refresh-edge-live-staged", Token);
        await edge.WriteStateFileAsync("edge-live@example.com", Token);

        TravelReserveCoordinator primaryReserve = primary.Services.GetRequiredService<TravelReserveCoordinator>();
        TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();

        TravelReserveCheckoutPayload checkedOut = (await primaryReserve.CheckoutAsync(_reserveOne, _edgeMachine, Token)).Value;
        (await edgeReserve.StoreLocalReserveAsync(
            new EdgeReserveDeposit(_reserveOne, _primaryMachine, checkedOut.SealedCredentials, checkedOut.Lease.Fingerprint, checkedOut.AccountBlock),
            Token)).IsSuccess.ShouldBeTrue();

        Result<EdgePreparedCheckin, string> firstPrepare = await edgeReserve.PrepareLocalCheckinAsync(_reserveOne, _primaryMachine, Token);
        firstPrepare.IsSuccess.ShouldBeTrue(firstPrepare.IsFailure ? firstPrepare.Error : null);

        string slotPairPath = Path.Combine(edge.ProfilesRoot, _reserveOne.Value, FileSystemCredentialPairStore.FileName);
        string checkinPairPath = edgeReserve.LocalCheckinPairPath(_reserveOne);
        File.Exists(slotPairPath).ShouldBeFalse();
        File.Exists(checkinPairPath).ShouldBeTrue();

        Result<AccountEmail, string> blockedSwitch = await edgeReserve.SwitchLocalWithReserveAsync(_reserveOne, Token);
        blockedSwitch.IsFailure.ShouldBeTrue();
        blockedSwitch.Error.ShouldContain("checkin in flight");

        Result<EdgePreparedCheckin, string> retryPrepare = await edgeReserve.PrepareLocalCheckinAsync(_reserveOne, _primaryMachine, Token);
        retryPrepare.IsSuccess.ShouldBeTrue(retryPrepare.IsFailure ? retryPrepare.Error : null);
        retryPrepare.Value.Fingerprint.ShouldBe(firstPrepare.Value.Fingerprint);

        (await edgeReserve.AbortLocalCheckinAsync(_reserveOne, Token)).IsSuccess.ShouldBeTrue();
        File.Exists(checkinPairPath).ShouldBeFalse();
        File.Exists(slotPairPath).ShouldBeTrue();

        EdgePreparedCheckin preparedAgain = (await edgeReserve.PrepareLocalCheckinAsync(_reserveOne, _primaryMachine, Token)).Value;
        (await edgeReserve.CompleteLocalCheckinCleanupAsync(_reserveOne, preparedAgain.Fingerprint, Token)).IsSuccess.ShouldBeTrue();
        File.Exists(checkinPairPath).ShouldBeFalse();
        Directory.Exists(edgeReserve.LocalCheckinDirectoryPath(_reserveOne)).ShouldBeFalse();
        File.Exists(Path.Combine(edge.ProfilesRoot, _reserveOne.Value, TravelReserveCoordinator.EdgeLeaseFileName)).ShouldBeFalse();
    }

    [Fact]
    public async Task DroppedCheckinResponseRetryReturnsOkCleansLocalCheckinAndLeavesZeroDuplicates()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = CreatePrimaryWithPeers(
            primaryKeys,
            [(_edgeMachine, edgeKeys, "singleSlotLeased")]);
        await primary.ParkedProfileAsync(_reserveOne.Value, "refresh-r1-drop200", Token);
        RefreshTokenFingerprint expectedFp = CredentialFiles.Pair("refresh-r1-drop200").Fingerprint;
        using HttpClient primaryClient = primary.CreateAnonymousClient();

        DropOnceCheckinResponseTransport? link = null;
        await using AppFactory edge = new(sharedStore: true);
        ConfigureEdgeWithPrimary(edge.ConfigPath, primaryKeys);
        edge.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(edgeKeys));
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(sp =>
            {
                link = new DropOnceCheckinResponseTransport(new DirectMeshHttpsTransport(
                    sp.GetRequiredService<IPeerCrypto>(),
                    primaryClient,
                    sp.GetRequiredService<RemotePeerRegistry>(),
                    sp.GetRequiredService<TimeProvider>()));
                return link;
            }));
        };
        await CredentialFiles.WriteAsync(edge.LiveDirectory, "refresh-edge-live-drop200", Token);
        await edge.WriteStateFileAsync("edge-live@example.com", Token);

        using HttpClient edgeClient = edge.CreateMutatingClient();
        using HttpResponseMessage checkoutResponse = await edgeClient.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/checkout", UriKind.Relative),
            new { email = _reserveOne.Value },
            Token);
        checkoutResponse.StatusCode.ShouldBe(HttpStatusCode.OK);

        link!.DropNextCheckinResponse = true;
        using HttpResponseMessage firstCheckin = await edgeClient.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/checkin", UriKind.Relative),
            new { email = _reserveOne.Value },
            Token);
        firstCheckin.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);

        (await HolderRecordFile.ReadAsync(Path.Combine(primary.ProfilesRoot, _reserveOne.Value), Token)).ShouldBeNull();
        CredentialPair? parkedOnPrimary = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(primary.ProfilesRoot, _reserveOne.Value, FileSystemCredentialPairStore.FileName), Token);
        parkedOnPrimary!.Fingerprint.ShouldBe(expectedFp);

        TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();
        File.Exists(edgeReserve.LocalCheckinPairPath(_reserveOne)).ShouldBeTrue();
        File.Exists(Path.Combine(edge.ProfilesRoot, _reserveOne.Value, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();

        using HttpResponseMessage blockedSwitch = await edgeClient.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/switch", UriKind.Relative),
            new { email = _reserveOne.Value },
            Token);
        blockedSwitch.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        using HttpResponseMessage retryCheckin = await edgeClient.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/checkin", UriKind.Relative),
            new { email = _reserveOne.Value },
            Token);
        retryCheckin.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject retryBody = (await retryCheckin.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        retryBody["checkedIn"]!.GetValue<bool>().ShouldBeTrue();
        retryBody["cleanedUp"]!.GetValue<bool>().ShouldBeTrue();

        File.Exists(edgeReserve.LocalCheckinPairPath(_reserveOne)).ShouldBeFalse();
        File.Exists(Path.Combine(edge.ProfilesRoot, _reserveOne.Value, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();
        File.Exists(Path.Combine(edge.ProfilesRoot, _reserveOne.Value, TravelReserveCoordinator.EdgeLeaseFileName)).ShouldBeFalse();
    }

    [Fact]
    public async Task InterruptedReserveSwitchAfterUnparkIsCompletedByReconciliationWithoutRebindingOutgoing()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory edge = CreateNode(
            edgeKeys,
            primaryKeys,
            new MachineConfiguration(_edgeMachine, "laptop-01", MachineRole.Edge, null, new TravelReserveConfiguration(2)),
            _primaryMachine);
        AccountEmail outgoingEmail = new("edge-live@example.com");
        await CredentialFiles.WriteAsync(edge.LiveDirectory, "refresh-outgoing-crash", Token);
        await edge.WriteStateFileAsync(outgoingEmail.Value, Token);
        await edge.ParkedProfileAsync(_reserveOne.Value, "refresh-reserve-crash", Token);

        RefreshTokenFingerprint outgoingFp = CredentialFiles.Pair("refresh-outgoing-crash").Fingerprint;
        RefreshTokenFingerprint incomingFp = CredentialFiles.Pair("refresh-reserve-crash").Fingerprint;
        LiveOwnerRecord ownerFile = new(edge.AppData, edge.Clock, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        await ownerFile.WriteAsync(outgoingFp, outgoingEmail, OAuthAccountBlock.FromJson(AppFactory.AccountJson(outgoingEmail.Value)), Token);

        ProfileFolderStore profiles = edge.Services.GetRequiredService<ProfileFolderStore>();
        FileSystemCredentialPairStore pairs = edge.Services.GetRequiredService<FileSystemCredentialPairStore>();
        await profiles.EnsureFolderAsync(outgoingEmail, Token);
        string outgoingFolder = profiles.FolderPathFor(outgoingEmail);
        string incomingFolder = profiles.FolderPathFor(_reserveOne);

        SwitchJournal journal = new(edge.AppData);
        await journal.WriteAsync(
            new SwitchJournalEntry(
                outgoingEmail,
                outgoingFp,
                outgoingFolder,
                _reserveOne,
                incomingFp,
                incomingFolder,
                SwitchStep.Unparked,
                edge.Clock.GetUtcNow()),
            Token);
        await pairs.MoveLiveToParkedAsync(outgoingFolder, Token);
        await pairs.MoveParkedToLiveAsync(incomingFolder, Token);

        TravelReserveCoordinator edgeReserve = edge.Services.GetRequiredService<TravelReserveCoordinator>();
        Result<AccountEmail, string> blocked = await edgeReserve.SwitchLocalWithReserveAsync(outgoingEmail, Token);
        blocked.IsFailure.ShouldBeTrue();
        blocked.Error.ShouldContain("switch journal is open");

        LiveDirectorySwitch reconciler = edge.Services.GetRequiredService<LiveDirectorySwitch>();
        ReconciliationReport report = await reconciler.ReconcileAsync(Token);
        report.SwitchingBlocked.ShouldBeFalse();

        OAuthAccountBlock? patchedState = await new ClaudeStateFile(edge.StateFilePath).ReadAccountBlockAsync(Token);
        patchedState.ShouldNotBeNull();
        patchedState.Email.ShouldBe(_reserveOne);

        JsonObject ownerJson = JsonNode.Parse(await File.ReadAllTextAsync(LiveOwnerRecord.PathUnder(edge.AppData), Token))!.AsObject();
        ownerJson["email"]!.GetValue<string>().ShouldBe(_reserveOne.Value);
        ownerJson["fingerprint"]!.GetValue<string>().ShouldBe(incomingFp.Sha256Hex);
        (await journal.ReadOpenAsync(Token)).ShouldBeNull();
    }

    [Fact]
    public async Task EdgeEnforcesOwnTravelReserveMaxSlotsBeforeContactingPrimary()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeZeroKeys = PeerKeyMaterial.Generate();
        using var edgeOneKeys = PeerKeyMaterial.Generate();
        MachineId edgeZeroId = MachineId.Parse("laptop-zero").Value;
        MachineId edgeOneId = MachineId.Parse("laptop-one").Value;

        await using AppFactory primary = CreatePrimaryWithPeers(
            primaryKeys,
            [(edgeZeroId, edgeZeroKeys, "singleSlotLeased"), (edgeOneId, edgeOneKeys, "singleSlotLeased")]);
        await primary.ParkedProfileAsync(_reserveOne.Value, "refresh-r1-cap", Token);
        await primary.ParkedProfileAsync(_reserveTwo.Value, "refresh-r2-cap", Token);
        using HttpClient primaryClient = primary.CreateAnonymousClient();

        CountingMeshTransport? zeroTransport = null;
        await using AppFactory edgeZero = CreateMeshEdgeWithMaxSlots(new MeshEdgeSpec(edgeZeroId, edgeZeroKeys, primaryKeys, 0), primaryClient, t => zeroTransport = t);
        using HttpClient zeroClient = edgeZero.CreateMutatingClient();
        using HttpResponseMessage zeroDenied = await zeroClient.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/checkout", UriKind.Relative),
            new { email = _reserveOne.Value },
            Token);
        zeroDenied.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        zeroTransport!.CheckoutCalls.ShouldBe(0);

        CountingMeshTransport? oneTransport = null;
        await using AppFactory edgeOne = CreateMeshEdgeWithMaxSlots(new MeshEdgeSpec(edgeOneId, edgeOneKeys, primaryKeys, 1), primaryClient, t => oneTransport = t);
        using HttpClient oneClient = edgeOne.CreateMutatingClient();
        using HttpResponseMessage firstOk = await oneClient.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/checkout", UriKind.Relative),
            new { email = _reserveOne.Value },
            Token);
        firstOk.StatusCode.ShouldBe(HttpStatusCode.OK);
        oneTransport!.CheckoutCalls.ShouldBe(1);

        using HttpResponseMessage secondDenied = await oneClient.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/checkout", UriKind.Relative),
            new { email = _reserveTwo.Value },
            Token);
        secondDenied.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        oneTransport.CheckoutCalls.ShouldBe(1);
    }

    private sealed record MeshEdgeSpec(MachineId Id, PeerKeyMaterial Keys, PeerKeyMaterial PrimaryKeys, int MaxSlots);

    private static AppFactory CreateMeshEdgeWithMaxSlots(
        MeshEdgeSpec spec,
        HttpClient primaryClient,
        Action<CountingMeshTransport> capture)
    {
        AppFactory edge = new(sharedStore: true);
        JsonObject config = JsonNode.Parse(File.ReadAllText(edge.ConfigPath))!.AsObject();
        config["machine"] = new JsonObject
        {
            ["id"] = spec.Id.Value,
            ["label"] = spec.Id.Value,
            ["role"] = "edge",
            ["travelReserve"] = new JsonObject { ["maxSlots"] = spec.MaxSlots },
        };
        config["remotePeers"] = new JsonArray(new JsonObject
        {
            ["machine"] = _primaryMachine.Value,
            ["label"] = _primaryMachine.Value,
            ["transport"] = "directMesh",
            ["baseUrl"] = "https://localhost/",
            ["pinnedPublicKey"] = spec.PrimaryKeys.PublicBundle.ToPinnedString(),
            ["scope"] = "fullOperator",
            ["sides"] = new JsonArray("windows", "wsl", "reserve"),
        });
        File.WriteAllText(edge.ConfigPath, config.ToJsonString());
        edge.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(spec.Keys));
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(sp =>
            {
                CountingMeshTransport transport = new(new DirectMeshHttpsTransport(
                    sp.GetRequiredService<IPeerCrypto>(),
                    primaryClient,
                    sp.GetRequiredService<RemotePeerRegistry>(),
                    sp.GetRequiredService<TimeProvider>()));
                capture(transport);
                return transport;
            }));
        };
        return edge;
    }

    private sealed class CountingMeshTransport(IPeerTransport inner) : IPeerTransport
    {
        public PeerTransportKind Kind => inner.Kind;

        public int CheckoutCalls { get; private set; }

        public Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken)
        {
            if (request.Operation == "POST /api/peer/v2/travel-reserve/checkout")
            {
                CheckoutCalls++;
            }

            return inner.SendAsync(request, cancellationToken);
        }

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            inner.ProbeAsync(target, cancellationToken);
    }

    private sealed class DropOnceCheckinResponseTransport(IPeerTransport inner) : IPeerTransport
    {
        public PeerTransportKind Kind => inner.Kind;

        public bool DropNextCheckinResponse { get; set; }

        public async Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken)
        {
            Result<PeerTransportResponse, string> answer = await inner.SendAsync(request, cancellationToken);
            if (DropNextCheckinResponse && request.Operation == "POST /api/peer/v2/travel-reserve/checkin")
            {
                DropNextCheckinResponse = false;
                return Result<PeerTransportResponse, string>.Failure("simulated dropped HTTP 200 after primary commit");
            }

            return answer;
        }

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            inner.ProbeAsync(target, cancellationToken);
    }

    private static void ConfigureEdgeWithPrimary(string configPath, PeerKeyMaterial primaryKeys)
    {
        JsonObject config = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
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
        File.WriteAllText(configPath, config.ToJsonString());
    }

    private sealed class ToggleableMeshTransport(IPeerTransport inner) : IPeerTransport
    {
        public PeerTransportKind Kind => inner.Kind;

        public bool Offline { get; set; }

        public Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken) =>
            Offline
                ? Task.FromResult(Result<PeerTransportResponse, string>.Failure("simulated offline"))
                : inner.SendAsync(request, cancellationToken);

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            Offline
                ? Task.FromResult(Result<Unit, string>.Failure("simulated offline"))
                : inner.ProbeAsync(target, cancellationToken);
    }

    private static AppFactory CreatePrimaryWithPeers(
        PeerKeyMaterial primaryKeys,
        IReadOnlyList<(MachineId Id, PeerKeyMaterial Keys, string Scope)> peers)
    {
        AppFactory factory = new(sharedStore: true);
        JsonObject config = JsonNode.Parse(File.ReadAllText(factory.ConfigPath))!.AsObject();
        config["machine"] = new JsonObject
        {
            ["id"] = _primaryMachine.Value,
            ["label"] = "Desktop",
            ["role"] = "primary",
            ["travelReserve"] = new JsonObject { ["maxSlots"] = 2 },
        };
        JsonArray remotePeers = [];
        foreach ((MachineId id, PeerKeyMaterial keys, string scope) in peers)
        {
            remotePeers.Add(new JsonObject
            {
                ["machine"] = id.Value,
                ["label"] = id.Value,
                ["transport"] = "directMesh",
                ["baseUrl"] = "https://localhost/",
                ["pinnedPublicKey"] = keys.PublicBundle.ToPinnedString(),
                ["scope"] = scope,
                ["sides"] = new JsonArray("windows", "wsl", "reserve"),
            });
        }

        config["remotePeers"] = remotePeers;
        File.WriteAllText(factory.ConfigPath, config.ToJsonString());
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton(primaryKeys));
        return factory;
    }

    private static DirectMeshHttpsTransport CreateTransport(AppFactory caller, HttpClient serverClient) =>
        new(
            caller.Services.GetRequiredService<IPeerCrypto>(),
            serverClient,
            caller.Services.GetRequiredService<RemotePeerRegistry>(),
            caller.Services.GetRequiredService<TimeProvider>());

    private static AppFactory CreateNode(
        PeerKeyMaterial ownKeys,
        PeerKeyMaterial remoteKeys,
        MachineConfiguration machine,
        MachineId remoteId)
    {
        AppFactory factory = new(sharedStore: true);
        JsonObject config = JsonNode.Parse(File.ReadAllText(factory.ConfigPath))!.AsObject();
        config["machine"] = new JsonObject
        {
            ["id"] = machine.Id.Value,
            ["label"] = machine.Label,
            ["role"] = machine.Role.ToString().ToLowerInvariant(),
            ["travelReserve"] = new JsonObject { ["maxSlots"] = machine.TravelReserve?.MaxSlots ?? TravelReserveConfiguration.DefaultMaxSlots },
        };
        config["remotePeers"] = new JsonArray(new JsonObject
        {
            ["machine"] = remoteId.Value,
            ["label"] = remoteId.Value,
            ["transport"] = "directMesh",
            ["baseUrl"] = "https://localhost/",
            ["pinnedPublicKey"] = remoteKeys.PublicBundle.ToPinnedString(),
            ["scope"] = "fullOperator",
            ["sides"] = new JsonArray("windows", "wsl", "reserve"),
        });
        File.WriteAllText(factory.ConfigPath, config.ToJsonString());
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton(ownKeys));
        return factory;
    }
}
