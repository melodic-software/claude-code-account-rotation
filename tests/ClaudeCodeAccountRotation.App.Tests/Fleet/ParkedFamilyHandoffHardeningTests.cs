using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

public sealed class ParkedFamilyHandoffHardeningTests
{
    private const string AlphaEmail = "alpha@example.com";
    private const string BetaEmail = "beta@example.com";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RetiredReceiptFailurePreventsStagingDeletionAndSuccessWritesReceiptBeforeDeleting()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-desk", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        string desktopBetaFolder = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-retire-order", Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha)).With(new RosterEntry(beta)),
            Token);

        IPeerTransport laptopTransport = mesh.Laptop.Services.GetRequiredService<IPeerTransport>();
        TargetId desktopTarget = new(InProcessPeerMesh.DesktopId, SideName.Windows);
        Result<PeerTransportResponse, string> pullResp = await laptopTransport.SendAsync(
            new PeerTransportRequest(desktopTarget, "POST /api/peer/families/pull", Encoding.UTF8.GetBytes(new JsonObject { ["email"] = BetaEmail }.ToJsonString()), mesh.Laptop.Clock.GetUtcNow()),
            Token);
        pullResp.IsSuccess.ShouldBeTrue();
        pullResp.Value.StatusCode.ShouldBe(StatusCodes.Status200OK);
        JsonObject pullBody = JsonNode.Parse(pullResp.Value.Payload.Span)!.AsObject();
        string handoffId = pullBody["handoffId"]!.GetValue<string>();
        string fingerprint = pullBody["fingerprint"]!.GetValue<string>();

        string stagingDir = Path.Combine(
            mesh.Desktop.ProfilesRoot,
            FileSystemCredentialPairStore.TransitDirectoryName,
            ParkedFamilyHandoffService.HandoffTransitDirectoryName,
            handoffId);
        File.Exists(Path.Combine(stagingDir, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();
        File.Exists(Path.Combine(desktopBetaFolder, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();

        string receiptsPath = Path.Combine(mesh.Desktop.AppData, "state", ParkedFamilyHandoffService.RetiredReceiptsFileName);
        Directory.CreateDirectory(receiptsPath);

        byte[] ackPayload = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["handoffId"] = handoffId,
            ["email"] = BetaEmail,
            ["fingerprint"] = fingerprint,
            ["accepted"] = true,
        }.ToJsonString());

        Result<PeerTransportResponse, string> failedAck = await laptopTransport.SendAsync(
            new PeerTransportRequest(desktopTarget, "POST /api/peer/families/pull/ack", ackPayload, mesh.Laptop.Clock.GetUtcNow()),
            Token);
        failedAck.IsSuccess.ShouldBeTrue();
        failedAck.Value.StatusCode.ShouldBe(StatusCodes.Status500InternalServerError);
        File.Exists(Path.Combine(stagingDir, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();

        Directory.Delete(receiptsPath);

        Result<PeerTransportResponse, string> okAck = await laptopTransport.SendAsync(
            new PeerTransportRequest(desktopTarget, "POST /api/peer/families/pull/ack", ackPayload, mesh.Laptop.Clock.GetUtcNow()),
            Token);
        okAck.IsSuccess.ShouldBeTrue();
        okAck.Value.StatusCode.ShouldBe(StatusCodes.Status200OK);
        Directory.Exists(stagingDir).ShouldBeFalse();
        File.Exists(receiptsPath).ShouldBeTrue();
        JsonObject receiptsJson = JsonNode.Parse(await File.ReadAllTextAsync(receiptsPath, Token))!.AsObject();
        receiptsJson["receipts"]![handoffId].ShouldNotBeNull();
    }

    [Fact]
    public async Task ReclaimSkipsAlreadyRetiredStagingDirectoryAndDeletesWithoutRestoringSourceSlot()
    {
        await using var mesh = InProcessPeerMesh.Create();
        string desktopBetaFolder = Path.Combine(mesh.Desktop.ProfilesRoot, BetaEmail);
        Directory.CreateDirectory(desktopBetaFolder);

        const string handoffId = "retiredstagingdir01";
        string stagingDir = Path.Combine(
            mesh.Desktop.ProfilesRoot,
            FileSystemCredentialPairStore.TransitDirectoryName,
            ParkedFamilyHandoffService.HandoffTransitDirectoryName,
            handoffId);
        Directory.CreateDirectory(stagingDir);
        await CredentialFiles.WriteAsync(stagingDir, "refresh-beta-already-retired", Token);

        DateTimeOffset now = mesh.Desktop.Clock.GetUtcNow();
        DateTimeOffset expired = now - TimeSpan.FromMinutes(10);
        await AtomicJsonFile.WriteAsync(
            Path.Combine(stagingDir, "handoff.json"),
            new JsonObject
            {
                ["handoffId"] = handoffId,
                ["email"] = BetaEmail,
                ["requesterMachine"] = InProcessPeerMesh.LaptopId.Value,
                ["sourceSlotPath"] = desktopBetaFolder,
                ["familyId"] = "default",
                ["fingerprint"] = CredentialFiles.Pair("refresh-beta-already-retired").Fingerprint.Sha256Hex,
                ["stagedAt"] = PeerSyncJson.FormatInstant(expired - TimeSpan.FromMinutes(1)),
                ["expiresAt"] = PeerSyncJson.FormatInstant(expired),
            },
            Token);

        string receiptsPath = Path.Combine(mesh.Desktop.AppData, "state", ParkedFamilyHandoffService.RetiredReceiptsFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(receiptsPath)!);
        await AtomicJsonFile.WriteAsync(
            receiptsPath,
            new JsonObject
            {
                ["receipts"] = new JsonObject
                {
                    [handoffId] = new JsonObject
                    {
                        ["requester"] = InProcessPeerMesh.LaptopId.Value,
                        ["retiredAt"] = PeerSyncJson.FormatInstant(now - TimeSpan.FromHours(30)),
                    },
                },
            },
            Token);

        (int reclaimed, _) = await mesh.Desktop.Services.GetRequiredService<ParkedFamilyHandoffService>().ReconcileAsync(Token);
        reclaimed.ShouldBe(0);
        File.Exists(Path.Combine(desktopBetaFolder, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();
        Directory.Exists(stagingDir).ShouldBeFalse();
    }

    [Theory]
    [InlineData("""{"handoffId":"PLACEHOLDER"}""")]
    [InlineData("""{"handoffId":"PLACEHOLDER","accepted":null}""")]
    [InlineData("""{"handoffId":"PLACEHOLDER","accepted":"true"}""")]
    [InlineData("""{"handoffId":"PLACEHOLDER","accepted":1}""")]
    [InlineData("""{"handoffId":"PLACEHOLDER","accepted":{}}""")]
    public async Task PullAckRejectsMissingOrNonBooleanAcceptedWith400WithoutRetiringStagedFamily(string payloadTemplate)
    {
        ArgumentNullException.ThrowIfNull(payloadTemplate);
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-desk", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        _ = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-bad-ack", Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha)).With(new RosterEntry(beta)),
            Token);

        IPeerTransport laptopTransport = mesh.Laptop.Services.GetRequiredService<IPeerTransport>();
        TargetId desktopTarget = new(InProcessPeerMesh.DesktopId, SideName.Windows);
        Result<PeerTransportResponse, string> pullResp = await laptopTransport.SendAsync(
            new PeerTransportRequest(desktopTarget, "POST /api/peer/families/pull", Encoding.UTF8.GetBytes(new JsonObject { ["email"] = BetaEmail }.ToJsonString()), mesh.Laptop.Clock.GetUtcNow()),
            Token);
        pullResp.IsSuccess.ShouldBeTrue();
        pullResp.Value.StatusCode.ShouldBe(StatusCodes.Status200OK);
        string handoffId = JsonNode.Parse(pullResp.Value.Payload.Span)!.AsObject()["handoffId"]!.GetValue<string>();

        string stagingDir = Path.Combine(
            mesh.Desktop.ProfilesRoot,
            FileSystemCredentialPairStore.TransitDirectoryName,
            ParkedFamilyHandoffService.HandoffTransitDirectoryName,
            handoffId);

        byte[] badAckPayload = Encoding.UTF8.GetBytes(payloadTemplate.Replace("PLACEHOLDER", handoffId, StringComparison.Ordinal));
        Result<PeerTransportResponse, string> badAck = await laptopTransport.SendAsync(
            new PeerTransportRequest(desktopTarget, "POST /api/peer/families/pull/ack", badAckPayload, mesh.Laptop.Clock.GetUtcNow()),
            Token);
        badAck.IsSuccess.ShouldBeTrue();
        badAck.Value.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
        File.Exists(Path.Combine(stagingDir, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();
    }

    [Fact]
    public async Task ConfirmedPendingAckPromotesStagedFamilyWithoutCallingSourceEvenAfterReceiptPruning()
    {
        await using var mesh = InProcessPeerMesh.Create();
        const string handoffId = "confirmedack0001";
        string stagedDir = Path.Combine(
            mesh.Laptop.ProfilesRoot,
            FileSystemCredentialPairStore.TransitDirectoryName,
            ParkedFamilyHandoffService.RequesterStagingDirectoryName,
            handoffId);
        Directory.CreateDirectory(stagedDir);
        await CredentialFiles.WriteAsync(stagedDir, "refresh-beta-confirmed", Token);

        string pendingDir = Path.Combine(mesh.Laptop.AppData, "state", ParkedFamilyHandoffService.PendingAcksDirectoryName);
        Directory.CreateDirectory(pendingDir);
        await AtomicJsonFile.WriteAsync(
            Path.Combine(pendingDir, handoffId + ".json"),
            new JsonObject
            {
                ["handoffId"] = handoffId,
                ["sourceMachine"] = InProcessPeerMesh.DesktopId.Value,
                ["email"] = BetaEmail,
                ["fingerprint"] = CredentialFiles.Pair("refresh-beta-confirmed").Fingerprint.Sha256Hex,
                ["stagedPath"] = Path.Combine(stagedDir, FileSystemCredentialPairStore.FileName),
                ["confirmed"] = true,
            },
            Token);

        mesh.AdvanceClocks(TimeSpan.FromHours(25));
        mesh.InterceptOperation = (_, op) => op == "POST /api/peer/families/pull/ack"
            ? new PeerTransportResponse(StatusCodes.Status409Conflict, """{"error":"reclaimed","reclaimed":true}"""u8.ToArray())
            : null;
        mesh.SentRequests.Clear();

        (_, int replayed) = await mesh.Laptop.Services.GetRequiredService<ParkedFamilyHandoffService>().ReconcileAsync(Token);
        replayed.ShouldBe(1);

        mesh.SentRequests.ShouldNotContain(static req => req.Operation == "POST /api/peer/families/pull/ack");
        Directory.Exists(stagedDir).ShouldBeFalse();
        Directory.GetFiles(pendingDir, "*.json").ShouldBeEmpty();
        string laptopBetaFolder = Path.Combine(mesh.Laptop.ProfilesRoot, BetaEmail);
        (await CredentialFiles.FingerprintAsync(laptopBetaFolder, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-beta-confirmed").Fingerprint);
    }

    [Fact]
    public async Task PromotionFailureAfter2xxAckPersistsConfirmedFlagAndReconcilesWithoutCallingSource()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-desk", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        _ = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-confirm-crash", Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha)).With(new RosterEntry(beta)),
            Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        (await mesh.Laptop.Services.GetRequiredService<PeerSyncService>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();

        List<IDisposable> laptopGateHold = [];
        mesh.BeforeOperationAsync = async (_, op, ct) =>
        {
            if (op == "POST /api/peer/families/pull/ack" && laptopGateHold.Count == 0)
            {
                laptopGateHold.Add(await mesh.Laptop.Services.GetRequiredService<CredentialMutationGate>()
                    .AcquireAsync(TimeSpan.FromSeconds(5), ct));
            }
        };

        ParkedFamilyHandoffService laptopHandoff = mesh.Laptop.Services.GetRequiredService<ParkedFamilyHandoffService>();
        try
        {
            Result<ParkedFamilyPullResult, string> pulled = await laptopHandoff.TryPullFromFleetAsync(beta, Token);
            pulled.IsFailure.ShouldBeTrue();
        }
        finally
        {
            foreach (IDisposable permit in laptopGateHold)
            {
                permit.Dispose();
            }

            mesh.BeforeOperationAsync = null;
        }

        string pendingDir = Path.Combine(mesh.Laptop.AppData, "state", ParkedFamilyHandoffService.PendingAcksDirectoryName);
        string pendingFile = Directory.GetFiles(pendingDir, "*.json").Single();
        JsonObject pendingJson = JsonNode.Parse(await File.ReadAllTextAsync(pendingFile, Token))!.AsObject();
        pendingJson["confirmed"]!.GetValue<bool>().ShouldBeTrue();

        mesh.Disconnected = true;
        mesh.AdvanceClocks(TimeSpan.FromHours(25));
        mesh.SentRequests.Clear();

        (_, int replayed) = await laptopHandoff.ReconcileAsync(Token);
        replayed.ShouldBe(1);
        mesh.SentRequests.ShouldBeEmpty();
        Directory.GetFiles(pendingDir, "*.json").ShouldBeEmpty();
        (await CredentialFiles.FingerprintAsync(Path.Combine(mesh.Laptop.ProfilesRoot, BetaEmail), Token))
            .ShouldBe(CredentialFiles.Pair("refresh-beta-confirm-crash").Fingerprint);
    }

    [Fact]
    public async Task MalformedSealedCredentialsJsonSendsAbortAckAndReclaimsSource()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-desk", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        string desktopBetaFolder = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-malformed-sealed", Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha)).With(new RosterEntry(beta)),
            Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        (await mesh.Laptop.Services.GetRequiredService<PeerSyncService>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();

        IPeerTransport laptopTransport = mesh.Laptop.Services.GetRequiredService<IPeerTransport>();
        TargetId desktopTarget = new(InProcessPeerMesh.DesktopId, SideName.Windows);
        Result<PeerTransportResponse, string> realPull = await laptopTransport.SendAsync(
            new PeerTransportRequest(desktopTarget, "POST /api/peer/families/pull", Encoding.UTF8.GetBytes(new JsonObject { ["email"] = BetaEmail }.ToJsonString()), mesh.Laptop.Clock.GetUtcNow()),
            Token);
        realPull.IsSuccess.ShouldBeTrue();
        JsonObject realBody = JsonNode.Parse(realPull.Value.Payload.Span)!.AsObject();
        realBody["sealedCredentials"] = "not-a-sealed-object";
        byte[] corruptedPullBytes = Encoding.UTF8.GetBytes(realBody.ToJsonString());

        mesh.SentRequests.Clear();
        mesh.InterceptOperation = (_, op) => op == "POST /api/peer/families/pull"
            ? new PeerTransportResponse(StatusCodes.Status200OK, corruptedPullBytes)
            : null;

        Result<ParkedFamilyPullResult, string> pulled = await mesh.Laptop.Services
            .GetRequiredService<ParkedFamilyHandoffService>()
            .TryPullFromFleetAsync(beta, Token);
        pulled.IsFailure.ShouldBeTrue();
        pulled.Error.ShouldContain("invalid sealed credentials payload");

        (MachineId From, MachineId To, string Operation, byte[] Payload) abortReq =
            mesh.SentRequests.Single(static r => r.Operation == "POST /api/peer/families/pull/ack");
        JsonNode.Parse(abortReq.Payload)!.AsObject()["accepted"]!.GetValue<bool>().ShouldBeFalse();

        File.Exists(Path.Combine(desktopBetaFolder, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();
        (await CredentialFiles.FingerprintAsync(desktopBetaFolder, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-beta-malformed-sealed").Fingerprint);
    }

    [Theory]
    [InlineData("{not-valid-json")]
    [InlineData("""{"claudeAiOauth":{"accessToken":12345,"refreshToken":"x","expiresAt":1}}""")]
    public async Task MalformedDecryptedCredentialJsonSendsAbortAckAndReclaimsSource(string malformedPlaintext)
    {
        ArgumentNullException.ThrowIfNull(malformedPlaintext);
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-desk", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        string desktopBetaFolder = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-malformed-plain", Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha)).With(new RosterEntry(beta)),
            Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        (await mesh.Laptop.Services.GetRequiredService<PeerSyncService>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();

        IPeerTransport laptopTransport = mesh.Laptop.Services.GetRequiredService<IPeerTransport>();
        TargetId desktopTarget = new(InProcessPeerMesh.DesktopId, SideName.Windows);
        Result<PeerTransportResponse, string> realPull = await laptopTransport.SendAsync(
            new PeerTransportRequest(desktopTarget, "POST /api/peer/families/pull", Encoding.UTF8.GetBytes(new JsonObject { ["email"] = BetaEmail }.ToJsonString()), mesh.Laptop.Clock.GetUtcNow()),
            Token);
        realPull.IsSuccess.ShouldBeTrue();
        JsonObject realBody = JsonNode.Parse(realPull.Value.Payload.Span)!.AsObject();
        string handoffId = realBody["handoffId"]!.GetValue<string>();
        string fingerprint = realBody["fingerprint"]!.GetValue<string>();

        byte[] invalidJsonPlaintext = Encoding.UTF8.GetBytes(malformedPlaintext);
        byte[] aad = ParkedFamilyHandoffService.PullAad(handoffId, BetaEmail, fingerprint);
        IPeerCrypto desktopCrypto = mesh.Desktop.Services.GetRequiredService<IPeerCrypto>();
        Result<SealedPeerPayload, string> sealedBad = desktopCrypto.Seal(invalidJsonPlaintext, InProcessPeerMesh.LaptopId, aad);
        sealedBad.IsSuccess.ShouldBeTrue();

        realBody["payloadSha256"] = Convert.ToHexStringLower(SHA256.HashData(invalidJsonPlaintext));
        realBody["sealedCredentials"] = JsonSerializer.SerializeToNode(PeerV2Protocol.ToWire(sealedBad.Value), PeerV2Protocol.JsonOptions);
        byte[] corruptedPullBytes = Encoding.UTF8.GetBytes(realBody.ToJsonString());

        mesh.SentRequests.Clear();
        mesh.InterceptOperation = (_, op) => op == "POST /api/peer/families/pull"
            ? new PeerTransportResponse(StatusCodes.Status200OK, corruptedPullBytes)
            : null;

        Result<ParkedFamilyPullResult, string> pulled = await mesh.Laptop.Services
            .GetRequiredService<ParkedFamilyHandoffService>()
            .TryPullFromFleetAsync(beta, Token);
        pulled.IsFailure.ShouldBeTrue();
        pulled.Error.ShouldContain("not valid JSON");

        (MachineId From, MachineId To, string Operation, byte[] Payload) abortReq =
            mesh.SentRequests.Single(static r => r.Operation == "POST /api/peer/families/pull/ack");
        JsonNode.Parse(abortReq.Payload)!.AsObject()["accepted"]!.GetValue<bool>().ShouldBeFalse();

        File.Exists(Path.Combine(desktopBetaFolder, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();
        (await CredentialFiles.FingerprintAsync(desktopBetaFolder, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-beta-malformed-plain").Fingerprint);
    }

    [Fact]
    public async Task APullLeavesNoDecryptedCredentialsInMemoryItOwned()
    {
        List<ReadOnlyMemory<byte>> unsealed = [];
        await using var mesh = InProcessPeerMesh.Create(laptopOverrides: services =>
        {
            ServiceDescriptor real = services.Last(static service => service.ServiceType == typeof(IPeerCrypto));
            services.Replace(ServiceDescriptor.Singleton<IPeerCrypto>(provider =>
                new RecordingCrypto((IPeerCrypto)real.ImplementationFactory!(provider), unsealed)));
        });
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;
        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-desk", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        _ = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-zeroed", Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(r => r.With(new RosterEntry(beta)), Token);
        (await mesh.Laptop.Services.GetRequiredService<PeerSyncService>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();

        Result<ParkedFamilyPullResult, string> pulled = await mesh.Laptop.Services
            .GetRequiredService<ParkedFamilyHandoffService>()
            .TryPullFromFleetAsync(beta, Token);

        pulled.IsSuccess.ShouldBeTrue(pulled.IsFailure ? pulled.Error : null);
        byte[] left = unsealed.ShouldHaveSingleItem().ToArray();
        left.ShouldNotBeEmpty();
        left.ShouldAllBe(static value => value == 0);
    }

    private sealed class RecordingCrypto(IPeerCrypto inner, List<ReadOnlyMemory<byte>> unsealed) : IPeerCrypto
    {
        public Result<PeerSignature, string> Sign(ReadOnlyMemory<byte> message) => inner.Sign(message);

        public Result<bool, string> Verify(ReadOnlyMemory<byte> message, PeerSignature signature, MachineId expectedSigner) =>
            inner.Verify(message, signature, expectedSigner);

        public Result<SealedPeerPayload, string> Seal(ReadOnlyMemory<byte> plaintext, MachineId recipient, ReadOnlyMemory<byte> associatedData) =>
            inner.Seal(plaintext, recipient, associatedData);

        public Result<ReadOnlyMemory<byte>, string> Unseal(SealedPeerPayload payload, MachineId expectedSender, ReadOnlyMemory<byte> associatedData)
        {
            Result<ReadOnlyMemory<byte>, string> opened = inner.Unseal(payload, expectedSender, associatedData);
            unsealed.Add(opened.Value);
            return opened;
        }
    }

    [Fact]
    public async Task UnreadableRetiredReceiptsFailClosedWithoutReclaimingOrOverwritingReceipts()
    {
        await using var mesh = InProcessPeerMesh.Create();
        string desktopBetaFolder = Path.Combine(mesh.Desktop.ProfilesRoot, BetaEmail);
        Directory.CreateDirectory(desktopBetaFolder);

        const string handoffId = "corruptreceipt001";
        string stagingDir = Path.Combine(
            mesh.Desktop.ProfilesRoot,
            FileSystemCredentialPairStore.TransitDirectoryName,
            ParkedFamilyHandoffService.HandoffTransitDirectoryName,
            handoffId);
        Directory.CreateDirectory(stagingDir);
        await CredentialFiles.WriteAsync(stagingDir, "refresh-beta-corrupt-receipt", Token);

        DateTimeOffset now = mesh.Desktop.Clock.GetUtcNow();
        DateTimeOffset expired = now - TimeSpan.FromMinutes(10);
        await AtomicJsonFile.WriteAsync(
            Path.Combine(stagingDir, "handoff.json"),
            new JsonObject
            {
                ["handoffId"] = handoffId,
                ["email"] = BetaEmail,
                ["requesterMachine"] = InProcessPeerMesh.LaptopId.Value,
                ["sourceSlotPath"] = desktopBetaFolder,
                ["familyId"] = "default",
                ["fingerprint"] = CredentialFiles.Pair("refresh-beta-corrupt-receipt").Fingerprint.Sha256Hex,
                ["stagedAt"] = PeerSyncJson.FormatInstant(expired - TimeSpan.FromMinutes(1)),
                ["expiresAt"] = PeerSyncJson.FormatInstant(expired),
            },
            Token);

        string receiptsPath = Path.Combine(mesh.Desktop.AppData, "state", ParkedFamilyHandoffService.RetiredReceiptsFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(receiptsPath)!);
        await File.WriteAllTextAsync(receiptsPath, "{corrupt-json", Token);

        ParkedFamilyHandoffService desktopHandoff = mesh.Desktop.Services.GetRequiredService<ParkedFamilyHandoffService>();
        (int reclaimedWhileUnreadable, _) = await desktopHandoff.ReconcileAsync(Token);
        reclaimedWhileUnreadable.ShouldBe(0);
        File.Exists(Path.Combine(desktopBetaFolder, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();
        Directory.Exists(stagingDir).ShouldBeTrue();

        IPeerTransport laptopTransport = mesh.Laptop.Services.GetRequiredService<IPeerTransport>();
        TargetId desktopTarget = new(InProcessPeerMesh.DesktopId, SideName.Windows);
        byte[] ackPayload = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["handoffId"] = handoffId,
            ["email"] = BetaEmail,
            ["fingerprint"] = CredentialFiles.Pair("refresh-beta-corrupt-receipt").Fingerprint.Sha256Hex,
            ["accepted"] = true,
        }.ToJsonString());
        Result<PeerTransportResponse, string> ackWhileUnreadable = await laptopTransport.SendAsync(
            new PeerTransportRequest(desktopTarget, "POST /api/peer/families/pull/ack", ackPayload, now),
            Token);
        ackWhileUnreadable.IsSuccess.ShouldBeTrue();
        ackWhileUnreadable.Value.StatusCode.ShouldBe(StatusCodes.Status500InternalServerError);
        (await File.ReadAllTextAsync(receiptsPath, Token)).ShouldBe("{corrupt-json");

        await AtomicJsonFile.WriteAsync(
            receiptsPath,
            new JsonObject
            {
                ["receipts"] = new JsonObject
                {
                    [handoffId] = new JsonObject
                    {
                        ["requester"] = InProcessPeerMesh.LaptopId.Value,
                        ["retiredAt"] = PeerSyncJson.FormatInstant(now - TimeSpan.FromMinutes(15)),
                    },
                },
            },
            Token);

        (int reclaimedAfterRecover, _) = await desktopHandoff.ReconcileAsync(Token);
        reclaimedAfterRecover.ShouldBe(0);
        File.Exists(Path.Combine(desktopBetaFolder, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();
        Directory.Exists(stagingDir).ShouldBeFalse();
    }

    [Theory]
    [InlineData("payloadSha256", null, "pull response is missing required fields")]
    [InlineData("payloadSha256", "00", "pulled credential SHA-256 verification failed")]
    [InlineData("fingerprint", "00", "could not unseal pulled family: sealed payload authentication failed")]
    public async Task ARefusedPullResponseSendsOneAbortAckCarryingTheFingerprintItWasGiven(string field, string? replacement, string expectedError)
    {
        await using var mesh = InProcessPeerMesh.Create(syncTimeoutOverride: TimeSpan.FromMinutes(1));
        AccountEmail beta = await ArrangeSpareBetaOnDesktopAsync(mesh, "refresh-beta-refused");
        JsonObject body = JsonNode.Parse((await PullFromDesktopAsync(mesh)).Payload.Span)!.AsObject();
        body[field] = replacement;
        AnswerPullsWith(mesh, body.ToJsonString());

        Result<ParkedFamilyPullResult, string> pulled = await mesh.Laptop.Services
            .GetRequiredService<ParkedFamilyHandoffService>()
            .TryPullFromFleetAsync(beta, Token);

        pulled.IsFailure.ShouldBeTrue();
        pulled.Error.ShouldBe(expectedError);
        JsonObject ack = SingleAck(mesh);
        ack["accepted"]!.GetValue<bool>().ShouldBeFalse();
        ack["handoffId"]!.GetValue<string>().ShouldBe(body["handoffId"]!.GetValue<string>());
        ack["fingerprint"]!.GetValue<string>().ShouldBe(body["fingerprint"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"handoffId":"../escape","sealedCredentials":"not-a-sealed-object"}""")]
    public async Task APullResponseWithoutAUsableHandoffIdSendsNoAck(string payload)
    {
        await using var mesh = InProcessPeerMesh.Create(syncTimeoutOverride: TimeSpan.FromMinutes(1));
        AccountEmail beta = await ArrangeSpareBetaOnDesktopAsync(mesh, "refresh-beta-no-id");
        AnswerPullsWith(mesh, payload);

        Result<ParkedFamilyPullResult, string> pulled = await mesh.Laptop.Services
            .GetRequiredService<ParkedFamilyHandoffService>()
            .TryPullFromFleetAsync(beta, Token);

        pulled.IsFailure.ShouldBeTrue();
        mesh.SentRequests.ShouldNotContain(static r => r.Operation == "POST /api/peer/families/pull/ack");
    }

    [Fact]
    public async Task APullOfALineageThisMachineAlreadyHoldsIsRefusedAndAborted()
    {
        await using var mesh = InProcessPeerMesh.Create(syncTimeoutOverride: TimeSpan.FromMinutes(1));
        AccountEmail beta = await ArrangeSpareBetaOnDesktopAsync(mesh, "refresh-beta-held-twice");
        _ = await mesh.Laptop.ParkedProfileAsync(BetaEmail, "refresh-beta-held-twice", Token);
        mesh.SentRequests.Clear();

        Result<ParkedFamilyPullResult, string> pulled = await mesh.Laptop.Services
            .GetRequiredService<ParkedFamilyHandoffService>()
            .TryPullFromFleetAsync(beta, Token);

        pulled.IsFailure.ShouldBeTrue();
        pulled.Error.ShouldBe("this machine already holds a credential pair of that token family");
        SingleAck(mesh)["accepted"]!.GetValue<bool>().ShouldBeFalse();
    }

    [Fact]
    public async Task ABusyGateOnTheSourceRefusesThePullWith503()
    {
        await using var mesh = InProcessPeerMesh.Create(syncTimeoutOverride: TimeSpan.FromMinutes(1));
        _ = await ArrangeSpareBetaOnDesktopAsync(mesh, "refresh-beta-source-busy");
        using IDisposable held = await mesh.Desktop.Services.GetRequiredService<CredentialMutationGate>().AcquireAsync(TimeSpan.Zero, Token);

        PeerTransportResponse answer = await PullFromDesktopAsync(mesh);

        answer.StatusCode.ShouldBe(StatusCodes.Status503ServiceUnavailable);
        JsonNode.Parse(answer.Payload.Span)!.AsObject()["error"]!.GetValue<string>().ShouldBe("another credential mutation is in progress");
    }

    [Fact]
    public async Task ABusyGateOnTheRequesterAbortsThePull()
    {
        await using var mesh = InProcessPeerMesh.Create(syncTimeoutOverride: TimeSpan.FromMinutes(1));
        AccountEmail beta = await ArrangeSpareBetaOnDesktopAsync(mesh, "refresh-beta-requester-busy");
        mesh.SentRequests.Clear();
        using IDisposable held = await mesh.Laptop.Services.GetRequiredService<CredentialMutationGate>().AcquireAsync(TimeSpan.Zero, Token);

        Result<ParkedFamilyPullResult, string> pulled = await mesh.Laptop.Services
            .GetRequiredService<ParkedFamilyHandoffService>()
            .TryPullFromFleetAsync(beta, Token);

        pulled.IsFailure.ShouldBeTrue();
        pulled.Error.ShouldBe("another credential mutation is in progress");
        SingleAck(mesh)["accepted"]!.GetValue<bool>().ShouldBeFalse();
    }

    [Fact]
    public async Task StartupStopsWaitingForASourceThatDoesNotAnswerAndKeepsItsPendingAcks()
    {
        SilentPeerTransport silent = new(TimeSpan.FromSeconds(10));
        AppFactory laptop = new();
        await WritePendingAckForDesktopAsync(laptop, "silentsource0001");
        await WritePendingAckForDesktopAsync(laptop, "silentsource0002");

        await using var mesh = InProcessPeerMesh.Create(
            laptopOverrides: services => services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(silent)),
            laptopFactory: laptop);

        silent.Asked.ShouldBeGreaterThan(0);
        silent.WaitedOut.ShouldBe(0);
        Directory.GetFiles(PendingAcksDirectory(laptop), "*.json").Length.ShouldBe(2);
    }

    private static string PendingAcksDirectory(AppFactory factory) =>
        Path.Combine(factory.AppData, "state", ParkedFamilyHandoffService.PendingAcksDirectoryName);

    private static async Task WritePendingAckForDesktopAsync(AppFactory factory, string handoffId)
    {
        Directory.CreateDirectory(PendingAcksDirectory(factory));
        await AtomicJsonFile.WriteAsync(
            Path.Combine(PendingAcksDirectory(factory), handoffId + ".json"),
            new JsonObject
            {
                ["handoffId"] = handoffId,
                ["sourceMachine"] = InProcessPeerMesh.DesktopId.Value,
                ["email"] = BetaEmail,
                ["fingerprint"] = CredentialFiles.Pair("refresh-" + handoffId).Fingerprint.Sha256Hex,
            },
            Token);
    }

    private static async Task<AccountEmail> ArrangeSpareBetaOnDesktopAsync(InProcessPeerMesh mesh, string refreshToken)
    {
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;
        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-desk", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        _ = await mesh.Desktop.ParkedProfileAsync(BetaEmail, refreshToken, Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha)).With(new RosterEntry(beta)),
            Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        (await mesh.Laptop.Services.GetRequiredService<PeerSyncService>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();
        return beta;
    }

    private static async Task<PeerTransportResponse> PullFromDesktopAsync(InProcessPeerMesh mesh)
    {
        Result<PeerTransportResponse, string> pulled = await mesh.Laptop.Services.GetRequiredService<IPeerTransport>().SendAsync(
            new PeerTransportRequest(
                new TargetId(InProcessPeerMesh.DesktopId, SideName.Windows),
                "POST /api/peer/families/pull",
                Encoding.UTF8.GetBytes(new JsonObject { ["email"] = BetaEmail }.ToJsonString()),
                mesh.Laptop.Clock.GetUtcNow()),
            Token);
        pulled.IsSuccess.ShouldBeTrue();
        return pulled.Value;
    }

    private static void AnswerPullsWith(InProcessPeerMesh mesh, string payload)
    {
        mesh.SentRequests.Clear();
        mesh.InterceptOperation = (_, op) => op == "POST /api/peer/families/pull"
            ? new PeerTransportResponse(StatusCodes.Status200OK, Encoding.UTF8.GetBytes(payload))
            : null;
    }

    [Theory]
    [InlineData(StatusCodes.Status400BadRequest, """{"error":"this page answers loopback requests only"}""")]
    [InlineData(StatusCodes.Status404NotFound, """{"error":"not found"}""")]
    [InlineData(StatusCodes.Status426UpgradeRequired, """{"error":"missing X-Ccar-Protocol-Version header; expected v2"}""")]
    public async Task ReplayReceivingHostRoutingOrVersionRefusalPreservesStagedPairUntilPeerUpgrades(
        int refusalStatus,
        string refusalBody)
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-desk", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        _ = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-mixed-version", Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha)).With(new RosterEntry(beta)),
            Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        (await mesh.Laptop.Services.GetRequiredService<PeerSyncService>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();

        bool dropFirstAckReply = true;
        mesh.InterceptOperation = (_, op) =>
        {
            if (op != "POST /api/peer/families/pull/ack" || !dropFirstAckReply)
            {
                return null;
            }

            dropFirstAckReply = false;
            return new PeerTransportResponse(StatusCodes.Status503ServiceUnavailable, """{"error":"transient reply loss"}"""u8.ToArray());
        };

        ParkedFamilyHandoffService laptopHandoff = mesh.Laptop.Services.GetRequiredService<ParkedFamilyHandoffService>();
        (await laptopHandoff.TryPullFromFleetAsync(beta, Token)).IsFailure.ShouldBeTrue();

        JsonObject firstAck = SingleAck(mesh);
        string capturedHandoffId = firstAck["handoffId"]!.GetValue<string>();
        ParkedFamilyHandoffService desktopHandoff = mesh.Desktop.Services.GetRequiredService<ParkedFamilyHandoffService>();
        HandoffEndpointResult retiredOnSource = await desktopHandoff.HandlePullAckAsync(
            new AuthenticatedPeerContext(
                mesh.Desktop.Services.GetRequiredService<RemotePeerRegistry>().ForMachine(InProcessPeerMesh.LaptopId)!,
                "laptop-key"),
            firstAck,
            Token);
        retiredOnSource.StatusCode.ShouldBe(StatusCodes.Status200OK);
        File.Exists(Path.Combine(mesh.Desktop.ProfilesRoot, BetaEmail, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();

        mesh.InterceptOperation = (_, op) => op == "POST /api/peer/families/pull/ack"
            ? new PeerTransportResponse(refusalStatus, Encoding.UTF8.GetBytes(refusalBody))
            : null;

        (_, int replayedDuringMismatch) = await laptopHandoff.ReconcileAsync(Token);
        replayedDuringMismatch.ShouldBe(0);

        string stagedFile = Path.Combine(
            mesh.Laptop.ProfilesRoot,
            FileSystemCredentialPairStore.TransitDirectoryName,
            ParkedFamilyHandoffService.RequesterStagingDirectoryName,
            capturedHandoffId,
            FileSystemCredentialPairStore.FileName);
        File.Exists(stagedFile).ShouldBeTrue();
        string pendingFile = Path.Combine(
            mesh.Laptop.AppData,
            "state",
            ParkedFamilyHandoffService.PendingAcksDirectoryName,
            capturedHandoffId + ".json");
        File.Exists(pendingFile).ShouldBeTrue();

        mesh.InterceptOperation = null;
        (_, int replayedAfterUpgrade) = await laptopHandoff.ReconcileAsync(Token);
        replayedAfterUpgrade.ShouldBe(1);

        File.Exists(pendingFile).ShouldBeFalse();
        File.Exists(stagedFile).ShouldBeFalse();
        string installedPath = Path.Combine(mesh.Laptop.ProfilesRoot, BetaEmail, FileSystemCredentialPairStore.FileName);
        File.Exists(installedPath).ShouldBeTrue();
        (await CredentialFiles.FingerprintAsync(Path.Combine(mesh.Laptop.ProfilesRoot, BetaEmail), Token))
            .ShouldBe(CredentialFiles.Pair("refresh-beta-mixed-version").Fingerprint);
    }

    private static JsonObject SingleAck(InProcessPeerMesh mesh) =>
        JsonNode.Parse(mesh.SentRequests.Single(static r => r.Operation == "POST /api/peer/families/pull/ack").Payload)!.AsObject();

    private sealed class SilentPeerTransport(TimeSpan timeout) : IPeerTransport
    {
        private int _asked;
        private int _waitedOut;

        public int Asked => Volatile.Read(ref _asked);

        public int WaitedOut => Volatile.Read(ref _waitedOut);

        public PeerTransportKind Kind => PeerTransportKind.DirectMesh;

        public async Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _asked);
            await Task.Delay(timeout, cancellationToken);
            Interlocked.Increment(ref _waitedOut);
            return Result<PeerTransportResponse, string>.Failure("the source did not answer");
        }

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            Task.FromResult(Result<Unit, string>.Failure("the source did not answer"));
    }
}
