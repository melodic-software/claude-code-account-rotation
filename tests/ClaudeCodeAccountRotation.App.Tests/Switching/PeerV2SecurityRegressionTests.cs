using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Endpoints;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

public sealed class PeerV2SecurityRegressionTests
{
    private const string Outgoing = "a@example.com";
    private const string Incoming = "b@example.com";
    private const string Attacker = "attacker@example.com";
    private static readonly MachineId _peerA = MachineId.Parse("desktop-01").Value;
    private static readonly MachineId _peerB = MachineId.Parse("desktop-02").Value;
    private static readonly MachineId _laptop = MachineId.Parse("laptop-01").Value;

    private static SideName RemoteLocalSide => PeerV2ImportHandler.LocalSideName;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PeerBCannotCommitAbortOrQueryStatusOfPeerAsInFlightImport()
    {
        using var laptopKeys = PeerKeyMaterial.Generate();
        using var peerAKeys = PeerKeyMaterial.Generate();
        using var peerBKeys = PeerKeyMaterial.Generate();

        await using AppFactory laptop = CreateTwoPeerNode(
            laptopKeys,
            peerAKeys,
            [RemoteLocalSide],
            peerBKeys,
            [RemoteLocalSide]);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        using HttpClient http = laptop.CreateAnonymousClient();
        (DirectMeshHttpsTransport transportA, EcdsaEcdhPeerCrypto cryptoA) = CreateClient(peerAKeys, laptopKeys, http, laptop.Clock);
        (DirectMeshHttpsTransport transportB, _) = CreateClient(peerBKeys, laptopKeys, http, laptop.Clock);

        TargetId target = new(_laptop, RemoteLocalSide);
        byte[] incomingBytes = Encoding.UTF8.GetBytes(CredentialFiles.Shape("refresh-b").ToJsonString());
        RefreshTokenFingerprint incomingFp = CredentialFiles.Pair("refresh-b").Fingerprint;
        byte[] aad = PeerV2Protocol.ImportAad(Incoming, RemoteLocalSide.Value, incomingFp.Sha256Hex);
        PeerV2Protocol.PeerV2ImportRequestBody importBody = new()
        {
            Email = Incoming,
            TargetSide = RemoteLocalSide.Value,
            Fingerprint = incomingFp.Sha256Hex,
            Account = AppFactory.AccountJson(Incoming),
            SealedCredentials = PeerV2Protocol.ToWire(cryptoA.Seal(incomingBytes, _laptop, aad).Value),
        };

        Result<PeerTransportResponse, string> imported = await transportA.SendAsync(
            new PeerTransportRequest(target, "POST /api/peer/v2/import", Serialize(importBody), laptop.Clock.GetUtcNow()),
            Token);
        imported.IsSuccess.ShouldBeTrue(imported.IsFailure ? imported.Error : null);
        imported.Value.StatusCode.ShouldBe(200);

        byte[] commitBytes = Serialize(new PeerV2Protocol.PeerV2CommitBody { Email = Incoming, TargetSide = RemoteLocalSide.Value });
        Result<PeerTransportResponse, string> peerBCommit = await transportB.SendAsync(
            new PeerTransportRequest(target, "POST /api/peer/v2/import/commit", commitBytes, laptop.Clock.GetUtcNow()),
            Token);
        peerBCommit.IsSuccess.ShouldBeTrue();
        peerBCommit.Value.StatusCode.ShouldBe(403);

        Result<PeerTransportResponse, string> peerBAbort = await transportB.SendAsync(
            new PeerTransportRequest(target, "POST /api/peer/v2/import/abort", commitBytes, laptop.Clock.GetUtcNow()),
            Token);
        peerBAbort.IsSuccess.ShouldBeTrue();
        peerBAbort.Value.StatusCode.ShouldBe(403);

        string statusOp = "GET /api/peer/v2/import-status?email=" + Uri.EscapeDataString(Incoming) + "&side=" + Uri.EscapeDataString(RemoteLocalSide.Value);
        Result<PeerTransportResponse, string> peerBStatus = await transportB.SendAsync(
            new PeerTransportRequest(target, statusOp, ReadOnlyMemory<byte>.Empty, laptop.Clock.GetUtcNow()),
            Token);
        peerBStatus.IsSuccess.ShouldBeTrue();
        peerBStatus.Value.StatusCode.ShouldBe(403);

        Result<PeerTransportResponse, string> peerAStatus = await transportA.SendAsync(
            new PeerTransportRequest(target, statusOp, ReadOnlyMemory<byte>.Empty, laptop.Clock.GetUtcNow()),
            Token);
        peerAStatus.IsSuccess.ShouldBeTrue();
        peerAStatus.Value.StatusCode.ShouldBe(200);

        Result<PeerTransportResponse, string> peerACommit = await transportA.SendAsync(
            new PeerTransportRequest(target, "POST /api/peer/v2/import/commit", commitBytes, laptop.Clock.GetUtcNow()),
            Token);
        peerACommit.IsSuccess.ShouldBeTrue();
        peerACommit.Value.StatusCode.ShouldBe(200);

        CredentialPair? liveNow = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(laptop.LiveDirectory, FileSystemCredentialPairStore.FileName),
            Token);
        liveNow!.Fingerprint.ShouldBe(incomingFp);
    }

    [Fact]
    public async Task PeerCannotTargetSideOutsideItsConfiguredPolicySidesOnAnySingleSlotRoute()
    {
        using var laptopKeys = PeerKeyMaterial.Generate();
        using var peerAKeys = PeerKeyMaterial.Generate();
        using var peerBKeys = PeerKeyMaterial.Generate();

        await using AppFactory laptop = CreateTwoPeerNode(
            laptopKeys,
            peerAKeys,
            [RemoteLocalSide],
            peerBKeys,
            [SideName.Wsl]);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        using HttpClient http = laptop.CreateAnonymousClient();
        (DirectMeshHttpsTransport transportB, EcdsaEcdhPeerCrypto cryptoB) = CreateClient(peerBKeys, laptopKeys, http, laptop.Clock);
        TargetId target = new(_laptop, RemoteLocalSide);

        byte[] incomingBytes = Encoding.UTF8.GetBytes(CredentialFiles.Shape("refresh-b").ToJsonString());
        RefreshTokenFingerprint incomingFp = CredentialFiles.Pair("refresh-b").Fingerprint;
        byte[] aad = PeerV2Protocol.ImportAad(Incoming, RemoteLocalSide.Value, incomingFp.Sha256Hex);
        PeerV2Protocol.PeerV2ImportRequestBody importBody = new()
        {
            Email = Incoming,
            TargetSide = RemoteLocalSide.Value,
            Fingerprint = incomingFp.Sha256Hex,
            Account = AppFactory.AccountJson(Incoming),
            SealedCredentials = PeerV2Protocol.ToWire(cryptoB.Seal(incomingBytes, _laptop, aad).Value),
        };
        byte[] commitBytes = Serialize(new PeerV2Protocol.PeerV2CommitBody { Email = Incoming, TargetSide = RemoteLocalSide.Value });
        string statusOp = "GET /api/peer/v2/import-status?email=" + Uri.EscapeDataString(Incoming) + "&side=" + Uri.EscapeDataString(RemoteLocalSide.Value);

        (await transportB.SendAsync(new PeerTransportRequest(target, "POST /api/peer/v2/import", Serialize(importBody), laptop.Clock.GetUtcNow()), Token))
            .Value.StatusCode.ShouldBe(403);
        (await transportB.SendAsync(new PeerTransportRequest(target, "POST /api/peer/v2/import/commit", commitBytes, laptop.Clock.GetUtcNow()), Token))
            .Value.StatusCode.ShouldBe(403);
        (await transportB.SendAsync(new PeerTransportRequest(target, "POST /api/peer/v2/import/abort", commitBytes, laptop.Clock.GetUtcNow()), Token))
            .Value.StatusCode.ShouldBe(403);
        (await transportB.SendAsync(new PeerTransportRequest(target, statusOp, ReadOnlyMemory<byte>.Empty, laptop.Clock.GetUtcNow()), Token))
            .Value.StatusCode.ShouldBe(403);
    }

    [Fact]
    public async Task MisbehavingPeerReturningAnotherEmailsOutgoingAccountBlockIsRejectedAndNeverOverwritesSlot()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        using var unusedKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateTwoPeerNode(
            laptopKeys,
            desktopKeys,
            [RemoteLocalSide],
            unusedKeys,
            [SideName.Wsl]);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        string root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        try
        {
            string live = Path.Combine(root, "live");
            string profiles = Path.Combine(root, "profiles");
            string appData = Path.Combine(root, "appdata");
            Directory.CreateDirectory(live);
            Directory.CreateDirectory(profiles);
            Directory.CreateDirectory(appData);

            using HttpClient http = laptop.CreateAnonymousClient();
            (DirectMeshHttpsTransport inner, EcdsaEcdhPeerCrypto crypto) = CreateClient(desktopKeys, laptopKeys, http, laptop.Clock);
            TamperingTransport tampering = new(inner, (operation, response) =>
            {
                if (operation is not ("POST /api/peer/v2/import" or "POST /api/peer/v2/import/commit"))
                {
                    return response;
                }

                JsonObject body = JsonNode.Parse(response.Payload.Span)!.AsObject();
                body["outgoingAccount"] = AppFactory.AccountJson(Attacker);
                return new PeerTransportResponse(response.StatusCode, Encoding.UTF8.GetBytes(body.ToJsonString()));
            });

            using CredentialMutationGate gate = new();
            SwitchOptions options = new(live, Path.Combine(root, ".claude.json"), profiles, appData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
            FileSystemCredentialPairStore pairs = new(live, profiles, laptop.Clock);
            ProfileFolderStore profileStore = new(profiles, NullLogger<ProfileFolderStore>.Instance);
            RemoteSwitchJournal journal = new(appData);
            QuotaState quota = new();
            using RemotePeerSwitch coordinator = new(
                tampering,
                crypto,
                new RemotePeerSwitchStorage(pairs, profileStore, journal, gate, options)
                {
                    Logins = new NoLoginsRunning(),
                    Recovery = new RecoveryFiles(options, pairs, profileStore, quota, NullLogger<RecoveryFiles>.Instance),
                    Quota = quota,
                },
                laptop.Clock);

            string incomingFolder = profileStore.FolderPathFor(new AccountEmail(Incoming));
            Directory.CreateDirectory(incomingFolder);
            await File.WriteAllTextAsync(Path.Combine(incomingFolder, FileSystemCredentialPairStore.FileName), CredentialFiles.Shape("refresh-b").ToJsonString(), Token);
            await File.WriteAllTextAsync(Path.Combine(incomingFolder, ProfileFolderStore.ProfileFileName), AppFactory.AccountJson(Incoming).ToJsonString(), Token);

            Result<RemoteSwitchOutcome, SwitchRefusal> outcome =
                await coordinator.SwitchToAsync(new TargetId(_laptop, RemoteLocalSide), new AccountEmail(Incoming), Token);

            outcome.IsSuccess.ShouldBeTrue(outcome.IsFailure ? outcome.Error.ToString() : null);
            string outgoingFolder = profileStore.FolderPathFor(new AccountEmail(Outgoing));
            OAuthAccountBlock? parkedBlock = await profileStore.ReadAccountAsync(outgoingFolder, Token);
            parkedBlock.ShouldNotBeNull();
            parkedBlock.Email.ShouldBe(new AccountEmail(Outgoing));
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
    public async Task LoginSupersedeFailsClosedWhenRemoteHolderIsOnlineOrUnreachable()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        using var unusedKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateTwoPeerNode(laptopKeys, desktopKeys, [RemoteLocalSide], unusedKeys, [SideName.Wsl]);
        using HttpClient laptopHttp = laptop.CreateAnonymousClient();

        bool remoteUnreachable = false;
        (DirectMeshHttpsTransport innerTransport, EcdsaEcdhPeerCrypto desktopCrypto) = CreateClient(desktopKeys, laptopKeys, laptopHttp, laptop.Clock);
        IPeerTransport transport = new ConditionalDropTransport(innerTransport, () => remoteUnreachable);
        RemotePeerConfiguration laptopPeer = new(
            _laptop,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, laptopHttp.BaseAddress!, laptopKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [RemoteLocalSide], RemotePeerPolicy.DefaultCommitBudget));

        await using AppFactory desktop = new(sharedStore: true);
        desktop.ConfigureMachine(_peerA, "Desktop", MachineRole.Primary);
        desktop.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(desktopKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([laptopPeer])));
            services.Replace(ServiceDescriptor.Singleton<IPeerCrypto>(desktopCrypto));
            services.Replace(ServiceDescriptor.Singleton(transport));
            services.Replace(ServiceDescriptor.Singleton(provider => new SharedStoreSlots(
                desktop.ProfilesRoot,
                enabled: true,
                provider.GetRequiredService<CredentialMutationGate>(),
                provider.GetRequiredService<ILoginSessionRunner>(),
                NullLogger<SharedStoreSlots>.Instance)
            {
                LocalMachine = _peerA,
            }));
        };

        AccountEmail heldAccount = new(Incoming);
        string folder = Path.Combine(desktop.ProfilesRoot, ProfileFolderName.FromEmail(heldAccount));
        Directory.CreateDirectory(folder);
        await HolderRecordFile.WriteAsync(
            folder,
            new HolderRecord(RemoteLocalSide, CredentialFiles.Pair("refresh-remote").Fingerprint, desktop.Clock.GetUtcNow(), _laptop),
            Token);

        using HttpClient client = desktop.CreateMutatingClient();
        (await client.PostAsJsonAsync(new Uri("/api/accounts", UriKind.Relative), new { email = Incoming }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        using HttpResponseMessage refusedOnline = await client.PostAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(Incoming) + "/login?supersede=true", UriKind.Relative),
            content: null,
            Token);
        refusedOnline.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await refusedOnline.Content.ReadAsStringAsync(Token)).ShouldContain("SideIsOnline");

        remoteUnreachable = true;
        using HttpResponseMessage refusedNoFlag = await client.PostAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(Incoming) + "/login", UriKind.Relative),
            content: null,
            Token);
        refusedNoFlag.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await refusedNoFlag.Content.ReadAsStringAsync(Token)).ShouldContain("HeldByOtherSide");

        using HttpResponseMessage refusedUnreachable = await client.PostAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(Incoming) + "/login?supersede=true", UriKind.Relative),
            content: null,
            Token);
        refusedUnreachable.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await refusedUnreachable.Content.ReadAsStringAsync(Token)).ShouldContain("RemoteUnreachable");
        (await SupersededFamilyFile.ReadAsync(folder, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task LoginSupersedeSucceedsWhenRemoteHostConfirmsHeldChildSideIsOffline()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using FollowerAppFactory laptopWsl = new();
        SideEndpointTests.PeerLink wslLink = new() { Offline = true };
        await using AppFactory laptop = new(sharedStore: true, profilesRoot: laptopWsl.Roots.Store, peerStorePath: laptopWsl.Roots.Store);
        laptop.ConfigureMachine(_laptop, "Laptop", MachineRole.Edge);
        HttpClient toWsl = laptopWsl.CreateDefaultClient(wslLink);
        RemotePeerConfiguration desktopPeer = new(
            _peerA,
            "Desktop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://desktop.local/"), desktopKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.SingleSlotLeased, [SideName.Wsl, RemoteLocalSide], RemotePeerPolicy.DefaultCommitBudget));
        laptop.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(laptopKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([desktopPeer])));
            services.Replace(ServiceDescriptor.Singleton(new PeerRegistry([new Peer(new HttpPeerRotationInstance(SideName.Wsl, toWsl), null, laptopWsl.Roots.Store)])));
        };

        using HttpClient laptopHttp = laptop.CreateAnonymousClient();
        (DirectMeshHttpsTransport transport, EcdsaEcdhPeerCrypto desktopCrypto) = CreateClient(desktopKeys, laptopKeys, laptopHttp, laptop.Clock);
        RemotePeerConfiguration laptopPeer = new(
            _laptop,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, laptopHttp.BaseAddress!, laptopKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Wsl, RemoteLocalSide], RemotePeerPolicy.DefaultCommitBudget));

        await using AppFactory desktop = new(sharedStore: true);
        desktop.ConfigureMachine(_peerA, "Desktop", MachineRole.Primary);
        desktop.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(desktopKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([laptopPeer])));
            services.Replace(ServiceDescriptor.Singleton<IPeerCrypto>(desktopCrypto));
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(transport));
            services.Replace(ServiceDescriptor.Singleton(provider => new SharedStoreSlots(
                desktop.ProfilesRoot,
                enabled: true,
                provider.GetRequiredService<CredentialMutationGate>(),
                provider.GetRequiredService<ILoginSessionRunner>(),
                NullLogger<SharedStoreSlots>.Instance)
            {
                LocalMachine = _peerA,
            }));
        };

        AccountEmail heldAccount = new(Incoming);
        string folder = Path.Combine(desktop.ProfilesRoot, ProfileFolderName.FromEmail(heldAccount));
        Directory.CreateDirectory(folder);
        await HolderRecordFile.WriteAsync(
            folder,
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-remote").Fingerprint, desktop.Clock.GetUtcNow(), _laptop),
            Token);

        using HttpClient client = desktop.CreateMutatingClient();
        (await client.PostAsJsonAsync(new Uri("/api/accounts", UriKind.Relative), new { email = Incoming }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        using HttpResponseMessage allowedOffline = await client.PostAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(Incoming) + "/login?supersede=true", UriKind.Relative),
            content: null,
            Token);
        allowedOffline.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await SupersededFamilyFile.ReadAsync(folder, Token)).ShouldNotBeNull();
    }

    [Fact]
    public async Task RemoteMachineSwitchEndpointReturns400ForPlainTextBodyAndSupportsEmptyBodyEmailQueryFallback()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        using var unusedKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateTwoPeerNode(laptopKeys, desktopKeys, [RemoteLocalSide], unusedKeys, [SideName.Wsl]);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        using HttpClient laptopHttp = laptop.CreateAnonymousClient();
        (DirectMeshHttpsTransport transport, EcdsaEcdhPeerCrypto desktopCrypto) = CreateClient(desktopKeys, laptopKeys, laptopHttp, laptop.Clock);
        RemotePeerConfiguration laptopPeer = new(
            _laptop,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, laptopHttp.BaseAddress!, laptopKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [RemoteLocalSide], RemotePeerPolicy.DefaultCommitBudget));

        await using AppFactory desktop = new(sharedStore: true);
        desktop.ConfigureMachine(_peerA, "Desktop", MachineRole.Primary);
        desktop.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(desktopKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([laptopPeer])));
            services.Replace(ServiceDescriptor.Singleton<IPeerCrypto>(desktopCrypto));
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(transport));
        };
        await desktop.ParkedProfileAsync(Incoming, "refresh-b", Token);

        using HttpClient client = desktop.CreateMutatingClient();
        string basePath = "/api/machines/" + _laptop.Value + "/sides/" + RemoteLocalSide.Value + "/switch";

        using StringContent textContent = new(Incoming, Encoding.UTF8, "text/plain");
        using HttpResponseMessage textResponse = await client.PostAsync(new Uri(basePath, UriKind.Relative), textContent, Token);
        textResponse.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using HttpResponseMessage queryFallback = await client.PostAsync(
            new Uri(basePath + "?email=" + Uri.EscapeDataString(Incoming), UriKind.Relative),
            content: null,
            Token);
        queryFallback.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject payload = (await queryFallback.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        payload["now"]!.GetValue<string>().ShouldBe(Incoming);
        payload["parkedAs"]!.GetValue<string>().ShouldBe(Outgoing);
    }

    [Fact]
    public async Task CommitAbortsWhenLivePairAppearsBetweenStageAndCommit()
    {
        using var laptopKeys = PeerKeyMaterial.Generate();
        using var peerAKeys = PeerKeyMaterial.Generate();
        using var peerBKeys = PeerKeyMaterial.Generate();

        await using AppFactory laptop = CreateTwoPeerNode(
            laptopKeys,
            peerAKeys,
            [RemoteLocalSide],
            peerBKeys,
            [RemoteLocalSide]);

        using HttpClient http = laptop.CreateAnonymousClient();
        (DirectMeshHttpsTransport transportA, EcdsaEcdhPeerCrypto cryptoA) = CreateClient(peerAKeys, laptopKeys, http, laptop.Clock);

        TargetId target = new(_laptop, RemoteLocalSide);
        byte[] incomingBytes = Encoding.UTF8.GetBytes(CredentialFiles.Shape("refresh-b").ToJsonString());
        RefreshTokenFingerprint incomingFp = CredentialFiles.Pair("refresh-b").Fingerprint;
        byte[] aad = PeerV2Protocol.ImportAad(Incoming, RemoteLocalSide.Value, incomingFp.Sha256Hex);
        PeerV2Protocol.PeerV2ImportRequestBody importBody = new()
        {
            Email = Incoming,
            TargetSide = RemoteLocalSide.Value,
            Fingerprint = incomingFp.Sha256Hex,
            Account = AppFactory.AccountJson(Incoming),
            SealedCredentials = PeerV2Protocol.ToWire(cryptoA.Seal(incomingBytes, _laptop, aad).Value),
        };

        Result<PeerTransportResponse, string> staged = await transportA.SendAsync(
            new PeerTransportRequest(target, "POST /api/peer/v2/import", Serialize(importBody), laptop.Clock.GetUtcNow()),
            Token);
        staged.IsSuccess.ShouldBeTrue(staged.IsFailure ? staged.Error : null);
        staged.Value.StatusCode.ShouldBe(200);

        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-fresh-cli-login", Token);

        byte[] commitBytes = Serialize(new PeerV2Protocol.PeerV2CommitBody { Email = Incoming, TargetSide = RemoteLocalSide.Value });
        Result<PeerTransportResponse, string> commit = await transportA.SendAsync(
            new PeerTransportRequest(target, "POST /api/peer/v2/import/commit", commitBytes, laptop.Clock.GetUtcNow()),
            Token);
        commit.IsSuccess.ShouldBeTrue();
        commit.Value.StatusCode.ShouldBe(409);

        CredentialPair? liveAfter = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(laptop.LiveDirectory, FileSystemCredentialPairStore.FileName),
            Token);
        liveAfter.ShouldNotBeNull();
        liveAfter.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-fresh-cli-login").Fingerprint);
    }

    [Fact]
    public async Task ImportStatusRejectsMalformedEmailWithBadRequest()
    {
        using var laptopKeys = PeerKeyMaterial.Generate();
        using var peerAKeys = PeerKeyMaterial.Generate();
        using var peerBKeys = PeerKeyMaterial.Generate();

        await using AppFactory laptop = CreateTwoPeerNode(
            laptopKeys,
            peerAKeys,
            [RemoteLocalSide],
            peerBKeys,
            [RemoteLocalSide]);

        using HttpClient http = laptop.CreateAnonymousClient();
        (DirectMeshHttpsTransport transportA, _) = CreateClient(peerAKeys, laptopKeys, http, laptop.Clock);
        TargetId target = new(_laptop, RemoteLocalSide);

        Result<PeerTransportResponse, string> malformed = await transportA.SendAsync(
            new PeerTransportRequest(
                target,
                "GET /api/peer/v2/import-status?email=not-an-email&side=" + Uri.EscapeDataString(RemoteLocalSide.Value),
                ReadOnlyMemory<byte>.Empty,
                laptop.Clock.GetUtcNow()),
            Token);
        malformed.IsSuccess.ShouldBeTrue();
        malformed.Value.StatusCode.ShouldBe(400);
    }

    [Fact]
    public async Task AlreadyImportedAnswerCompletesWithoutAbortingOrUnclaiming()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        using var unusedKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateTwoPeerNode(laptopKeys, desktopKeys, [RemoteLocalSide], unusedKeys, [SideName.Wsl]);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        using HttpClient laptopHttp = laptop.CreateAnonymousClient();
        (DirectMeshHttpsTransport rawTransport, EcdsaEcdhPeerCrypto desktopCrypto) = CreateClient(desktopKeys, laptopKeys, laptopHttp, laptop.Clock);
        bool sawAbort = false;
        IPeerTransport alreadyImportedTransport = new AlreadyImportedTransport(rawTransport, () => sawAbort = true);
        RemotePeerConfiguration laptopPeer = new(
            _laptop,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, laptopHttp.BaseAddress!, laptopKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [RemoteLocalSide], RemotePeerPolicy.DefaultCommitBudget));

        await using AppFactory desktop = new(sharedStore: true);
        desktop.ConfigureMachine(_peerA, "Desktop", MachineRole.Primary);
        desktop.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(desktopKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([laptopPeer])));
            services.Replace(ServiceDescriptor.Singleton<IPeerCrypto>(desktopCrypto));
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(alreadyImportedTransport));
        };
        await desktop.ParkedProfileAsync(Incoming, "refresh-b", Token);

        RemotePeerSwitch switcher = desktop.Services.GetRequiredService<RemotePeerSwitch>();
        Result<RemoteSwitchOutcome, SwitchRefusal> switched = await switcher.SwitchToAsync(
            new TargetId(_laptop, RemoteLocalSide),
            new AccountEmail(Incoming),
            Token);
        switched.IsSuccess.ShouldBeTrue(switched.IsFailure ? switched.Error.ToString() : null);
        sawAbort.ShouldBeFalse();

        string incomingSlot = Path.Combine(desktop.ProfilesRoot, ProfileFolderName.FromEmail(new AccountEmail(Incoming)));
        File.Exists(Path.Combine(incomingSlot, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();
        (await HolderRecordFile.ReadAsync(incomingSlot, Token)).ShouldNotBeNull();
    }

    [Fact]
    public async Task PeerDashboardResolvesLiveOwnerWhenStateFileIsStale()
    {
        using var laptopKeys = PeerKeyMaterial.Generate();
        using var peerAKeys = PeerKeyMaterial.Generate();
        using var peerBKeys = PeerKeyMaterial.Generate();

        await using AppFactory laptop = CreateTwoPeerNode(
            laptopKeys,
            peerAKeys,
            [RemoteLocalSide],
            peerBKeys,
            [RemoteLocalSide]);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-b", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        LiveOwnerRecord liveOwner = new(laptop.AppData, laptop.Clock, NullLogger<LiveOwnerRecord>.Instance);
        await liveOwner.WriteAsync(
            CredentialFiles.Pair("refresh-b").Fingerprint,
            new AccountEmail(Incoming),
            OAuthAccountBlock.FromJson(AppFactory.AccountJson(Incoming)),
            Token);

        using HttpClient http = laptop.CreateAnonymousClient();
        (DirectMeshHttpsTransport transportA, _) = CreateClient(peerAKeys, laptopKeys, http, laptop.Clock);
        TargetId target = new(_laptop, RemoteLocalSide);

        Result<PeerTransportResponse, string> response = await transportA.SendAsync(
            new PeerTransportRequest(target, "GET /api/peer/v2/dashboard", ReadOnlyMemory<byte>.Empty, laptop.Clock.GetUtcNow()),
            Token);
        response.IsSuccess.ShouldBeTrue(response.IsFailure ? response.Error : null);
        response.Value.StatusCode.ShouldBe(200);

        PeerV2Protocol.PeerV2DashboardView? dashboard =
            JsonSerializer.Deserialize<PeerV2Protocol.PeerV2DashboardView>(response.Value.Payload.Span, PeerV2Protocol.JsonOptions);
        dashboard.ShouldNotBeNull();
        PeerV2Protocol.PeerV2SideView localSide = dashboard.Sides.ShouldHaveSingleItem();
        localSide.LiveAccount.ShouldBe(Incoming);
        localSide.LiveAccountBlock?["emailAddress"]?.GetValue<string>().ShouldBe(Incoming);
    }

    [Fact]
    public async Task ReconcileResolvesForwardFromDurableReceiptAfterTargetSwitchesAway()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        using var unusedKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateTwoPeerNode(laptopKeys, desktopKeys, [RemoteLocalSide], unusedKeys, [SideName.Wsl]);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        using HttpClient laptopHttp = laptop.CreateAnonymousClient();
        (DirectMeshHttpsTransport rawTransport, EcdsaEcdhPeerCrypto desktopCrypto) = CreateClient(desktopKeys, laptopKeys, laptopHttp, laptop.Clock);
        DropCommitReplyTransport droppingTransport = new(rawTransport);
        RemotePeerConfiguration laptopPeer = new(
            _laptop,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, laptopHttp.BaseAddress!, laptopKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [RemoteLocalSide], RemotePeerPolicy.DefaultCommitBudget));

        await using AppFactory desktop = new(sharedStore: true);
        desktop.ConfigureMachine(_peerA, "Desktop", MachineRole.Primary);
        desktop.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(desktopKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([laptopPeer])));
            services.Replace(ServiceDescriptor.Singleton<IPeerCrypto>(desktopCrypto));
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(droppingTransport));
        };
        await desktop.ParkedProfileAsync(Incoming, "refresh-b", Token);

        RemotePeerSwitch switcher = desktop.Services.GetRequiredService<RemotePeerSwitch>();
        Result<RemoteSwitchOutcome, SwitchRefusal> stalled = await switcher.SwitchToAsync(
            new TargetId(_laptop, RemoteLocalSide),
            new AccountEmail(Incoming),
            Token);
        stalled.IsFailure.ShouldBeTrue();
        stalled.Error.ShouldBe(SwitchRefusal.SideOffline);

        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-c", Token);
        await laptop.WriteStateFileAsync("c@example.com", Token);
        LiveOwnerRecord laptopLiveOwner = new(laptop.AppData, laptop.Clock, NullLogger<LiveOwnerRecord>.Instance);
        await laptopLiveOwner.WriteAsync(
            CredentialFiles.Pair("refresh-c").Fingerprint,
            new AccountEmail("c@example.com"),
            OAuthAccountBlock.FromJson(AppFactory.AccountJson("c@example.com")),
            Token);

        RemoteSwitchReconciliation reconciled = await switcher.ReconcileAsync(Token);
        reconciled.Resolved.ShouldBeTrue(reconciled.Outcome);

        string incomingSlot = Path.Combine(desktop.ProfilesRoot, ProfileFolderName.FromEmail(new AccountEmail(Incoming)));
        File.Exists(Path.Combine(incomingSlot, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();
        (await HolderRecordFile.ReadAsync(incomingSlot, Token)).ShouldNotBeNull();

        string outgoingSlot = Path.Combine(desktop.ProfilesRoot, ProfileFolderName.FromEmail(new AccountEmail(Outgoing)));
        CredentialPair? parkedOutgoing = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(outgoingSlot, FileSystemCredentialPairStore.FileName),
            Token);
        parkedOutgoing.ShouldNotBeNull();
        parkedOutgoing.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
    }

    [Fact]
    public async Task ImportStatusRejectsDifferentSessionFamilyForSameEmailWhenFingerprintDiffers()
    {
        using var laptopKeys = PeerKeyMaterial.Generate();
        using var peerAKeys = PeerKeyMaterial.Generate();
        using var peerBKeys = PeerKeyMaterial.Generate();

        await using AppFactory laptop = CreateTwoPeerNode(
            laptopKeys,
            peerAKeys,
            [RemoteLocalSide],
            peerBKeys,
            [RemoteLocalSide]);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-family-2", Token);
        await laptop.WriteStateFileAsync(Incoming, Token);

        using HttpClient http = laptop.CreateAnonymousClient();
        (DirectMeshHttpsTransport transportA, _) = CreateClient(peerAKeys, laptopKeys, http, laptop.Clock);
        TargetId target = new(_laptop, RemoteLocalSide);

        string unmatchedFp = CredentialFiles.Pair("refresh-family-1").Fingerprint.Sha256Hex;
        string statusOp = "GET /api/peer/v2/import-status?email="
            + Uri.EscapeDataString(Incoming)
            + "&side=" + Uri.EscapeDataString(RemoteLocalSide.Value)
            + "&fingerprint=" + Uri.EscapeDataString(unmatchedFp);
        Result<PeerTransportResponse, string> response = await transportA.SendAsync(
            new PeerTransportRequest(target, statusOp, ReadOnlyMemory<byte>.Empty, laptop.Clock.GetUtcNow()),
            Token);
        response.IsSuccess.ShouldBeTrue(response.IsFailure ? response.Error : null);
        response.Value.StatusCode.ShouldBe(200);

        PeerV2Protocol.PeerV2ImportStatusView? status =
            JsonSerializer.Deserialize<PeerV2Protocol.PeerV2ImportStatusView>(response.Value.Payload.Span, PeerV2Protocol.JsonOptions);
        status.ShouldNotBeNull();
        status.Imported.ShouldBeFalse();
    }

    [Fact]
    public async Task RemoteSwitchSelectsSecondarySessionFamilyWhenPrimarySlotIsHeldAndReturnsItThere()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        using var unusedKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = CreateTwoPeerNode(laptopKeys, desktopKeys, [RemoteLocalSide], unusedKeys, [SideName.Wsl]);
        await CredentialFiles.WriteAsync(laptop.LiveDirectory, "refresh-a", Token);
        await laptop.WriteStateFileAsync(Outgoing, Token);

        using HttpClient laptopHttp = laptop.CreateAnonymousClient();
        (DirectMeshHttpsTransport transport, EcdsaEcdhPeerCrypto desktopCrypto) = CreateClient(desktopKeys, laptopKeys, laptopHttp, laptop.Clock);
        RemotePeerConfiguration laptopPeer = new(
            _laptop,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, laptopHttp.BaseAddress!, laptopKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [RemoteLocalSide], RemotePeerPolicy.DefaultCommitBudget));

        await using AppFactory desktop = new(sharedStore: true);
        desktop.ConfigureMachine(_peerA, "Desktop", MachineRole.Primary);
        desktop.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(desktopKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([laptopPeer])));
            services.Replace(ServiceDescriptor.Singleton<IPeerCrypto>(desktopCrypto));
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(transport));
        };

        string incomingRoot = await desktop.ParkedProfileAsync(Incoming, "refresh-primary", Token);
        File.Delete(Path.Combine(incomingRoot, FileSystemCredentialPairStore.FileName));
        await CredentialFiles.WriteAsync(desktop.LiveDirectory, "refresh-primary", Token);
        await desktop.WriteStateFileAsync(Incoming, Token);
        await HolderRecordFile.WriteAsync(
            incomingRoot,
            new HolderRecord(SideName.Windows, CredentialFiles.Pair("refresh-primary").Fingerprint, desktop.Clock.GetUtcNow(), _peerA),
            Token);

        string secondarySlot = SessionFamilyStore.SlotPathFor(incomingRoot, SessionFamilyId.Parse("s-2").Value);
        Directory.CreateDirectory(secondarySlot);
        await CredentialFiles.WriteAsync(secondarySlot, "refresh-secondary", Token);

        RemotePeerSwitch switcher = desktop.Services.GetRequiredService<RemotePeerSwitch>();
        Result<RemoteSwitchOutcome, SwitchRefusal> switchedIn = await switcher.SwitchToAsync(
            new TargetId(_laptop, RemoteLocalSide),
            new AccountEmail(Incoming),
            Token);
        switchedIn.IsSuccess.ShouldBeTrue(switchedIn.IsFailure ? switchedIn.Error.ToString() : null);

        File.Exists(Path.Combine(secondarySlot, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();
        HolderRecord? secondaryHolder = await HolderRecordFile.ReadAsync(secondarySlot, Token);
        secondaryHolder.ShouldNotBeNull();
        secondaryHolder.Machine.ShouldBe(_laptop);
        secondaryHolder.SessionFamily.ShouldBe(SessionFamilyId.Parse("s-2").Value);

        CredentialPair? laptopLive = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(laptop.LiveDirectory, FileSystemCredentialPairStore.FileName),
            Token);
        laptopLive.ShouldNotBeNull();
        laptopLive.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-secondary").Fingerprint);

        Result<RemoteSwitchOutcome, SwitchRefusal> switchedBack = await switcher.SwitchToAsync(
            new TargetId(_laptop, RemoteLocalSide),
            new AccountEmail(Outgoing),
            Token);
        switchedBack.IsSuccess.ShouldBeTrue(switchedBack.IsFailure ? switchedBack.Error.ToString() : null);

        CredentialPair? parkedBack = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(secondarySlot, FileSystemCredentialPairStore.FileName),
            Token);
        parkedBack.ShouldNotBeNull();
        parkedBack.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-secondary").Fingerprint);
        (await HolderRecordFile.ReadAsync(secondarySlot, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task EveryPeerV2EndpointDeclaresRequiredPeerCapabilityMetadata()
    {
        await using AppFactory app = new();
        _ = app.CreateClient();
        EndpointDataSource dataSource = app.Services.GetRequiredService<EndpointDataSource>();
        List<RouteEndpoint> peerRoutes = [.. dataSource.Endpoints
            .OfType<RouteEndpoint>()
            .Where(static endpoint =>
                endpoint.RoutePattern.RawText is string raw
                && raw.StartsWith("/api/peer/v2", StringComparison.Ordinal))];

        peerRoutes.Count.ShouldBeGreaterThanOrEqualTo(9);
        foreach (RouteEndpoint route in peerRoutes)
        {
            route.Metadata.GetMetadata<RequiredPeerCapability>().ShouldNotBeNull(route.RoutePattern.RawText);
        }
    }

    [Fact]
    public async Task ReceiptStorePrunesPerCallerWithoutEvictingOfflinePeersReceipt()
    {
        string root = Path.Combine(Path.GetTempPath(), "ccar-receipt-store-" + Guid.NewGuid().ToString("N"));
        try
        {
            PeerV2ImportReceiptStore store = new(root);
            RefreshTokenFingerprint peerAFp = CredentialFiles.Pair("refresh-offline-peer-a").Fingerprint;
            await store.RecordAsync(
                new PeerV2ImportReceipt(_peerA, new AccountEmail(Incoming), RemoteLocalSide, peerAFp, null, null, null, DateTimeOffset.UtcNow),
                Token);

            for (int index = 0; index < 80; index++)
            {
                RefreshTokenFingerprint fp = CredentialFiles.Pair("refresh-peer-b-" + index).Fingerprint;
                await store.RecordAsync(
                    new PeerV2ImportReceipt(_peerB, new AccountEmail(Outgoing), RemoteLocalSide, fp, null, null, null, DateTimeOffset.UtcNow),
                    Token);
            }

            Result<PeerV2ImportReceipt?, string> retained = await store.FindAsync(_peerA, new AccountEmail(Incoming), RemoteLocalSide, peerAFp, Token);
            retained.IsSuccess.ShouldBeTrue(retained.IsFailure ? retained.Error : null);
            retained.Value.ShouldNotBeNull();
            retained.Value.IncomingFingerprint.ShouldBe(peerAFp);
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
    public async Task ImportStatusFailsClosedWith503WhenReceiptFileIsCorrupt()
    {
        using var laptopKeys = PeerKeyMaterial.Generate();
        using var peerAKeys = PeerKeyMaterial.Generate();
        using var peerBKeys = PeerKeyMaterial.Generate();

        await using AppFactory laptop = CreateTwoPeerNode(
            laptopKeys,
            peerAKeys,
            [RemoteLocalSide],
            peerBKeys,
            [RemoteLocalSide]);
        string stateDir = Path.Combine(laptop.AppData, "state");
        Directory.CreateDirectory(stateDir);
        await File.WriteAllTextAsync(Path.Combine(stateDir, "peer-v2-import-receipts.json"), "{corrupt", Token);

        using HttpClient http = laptop.CreateAnonymousClient();
        (DirectMeshHttpsTransport transportA, _) = CreateClient(peerAKeys, laptopKeys, http, laptop.Clock);
        TargetId target = new(_laptop, RemoteLocalSide);

        Result<PeerTransportResponse, string> response = await transportA.SendAsync(
            new PeerTransportRequest(
                target,
                "GET /api/peer/v2/import-status?email=" + Uri.EscapeDataString(Incoming) + "&side=" + Uri.EscapeDataString(RemoteLocalSide.Value),
                ReadOnlyMemory<byte>.Empty,
                laptop.Clock.GetUtcNow()),
            Token);
        response.IsSuccess.ShouldBeTrue(response.IsFailure ? response.Error : null);
        response.Value.StatusCode.ShouldBe(503);
    }

    private sealed class DropCommitReplyTransport(IPeerTransport inner) : IPeerTransport
    {
        private bool _dropped;

        public PeerTransportKind Kind => inner.Kind;

        public async Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken)
        {
            Result<PeerTransportResponse, string> response = await inner.SendAsync(request, cancellationToken);
            if (!_dropped && request.Operation == "POST /api/peer/v2/import/commit")
            {
                _dropped = true;
                return Result<PeerTransportResponse, string>.Failure("simulated lost commit response");
            }

            return response;
        }

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            inner.ProbeAsync(target, cancellationToken);
    }

    private sealed class AlreadyImportedTransport(IPeerTransport inner, Action onAbort) : IPeerTransport
    {
        public PeerTransportKind Kind => inner.Kind;

        public async Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken)
        {
            if (request.Operation.Contains("/import/abort", StringComparison.Ordinal))
            {
                onAbort();
            }

            if (request.Operation == "POST /api/peer/v2/import")
            {
                byte[] body = Serialize(new PeerV2Protocol.PeerV2ImportAnswerView
                {
                    Outgoing = Outgoing,
                    ExportedFingerprint = CredentialFiles.Pair("refresh-a").Fingerprint.Sha256Hex,
                    AlreadyImported = true,
                });
                return Result<PeerTransportResponse, string>.Success(new PeerTransportResponse(200, body));
            }

            return await inner.SendAsync(request, cancellationToken);
        }

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            inner.ProbeAsync(target, cancellationToken);
    }

    private static AppFactory CreateTwoPeerNode(
        PeerKeyMaterial serverKeys,
        PeerKeyMaterial peerAKeys,
        IReadOnlyList<SideName> peerASides,
        PeerKeyMaterial peerBKeys,
        IReadOnlyList<SideName> peerBSides)
    {
        AppFactory server = new();
        server.ConfigureMachine(_laptop, "Laptop", MachineRole.Edge);
        RemotePeerConfiguration peerA = new(
            _peerA,
            "Desktop A",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://desktop-a.local/"), peerAKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.SingleSlotLeased, peerASides, RemotePeerPolicy.DefaultCommitBudget));
        RemotePeerConfiguration peerB = new(
            _peerB,
            "Desktop B",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://desktop-b.local/"), peerBKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.SingleSlotLeased, peerBSides, RemotePeerPolicy.DefaultCommitBudget));
        server.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(serverKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([peerA, peerB])));
        };
        return server;
    }

    private static (DirectMeshHttpsTransport Transport, EcdsaEcdhPeerCrypto Crypto) CreateClient(
        PeerKeyMaterial callerKeys,
        PeerKeyMaterial serverKeys,
        HttpClient http,
        TimeProvider clock)
    {
        RemotePeerConfiguration serverPeer = new(
            _laptop,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, http.BaseAddress!, serverKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows, SideName.Wsl, RemoteLocalSide], RemotePeerPolicy.DefaultCommitBudget));
        RemotePeerRegistry registry = new([serverPeer]);
        EcdsaEcdhPeerCrypto crypto = new(callerKeys, registry.PinnedBundles());
        return (new DirectMeshHttpsTransport(crypto, http, registry, clock), crypto);
    }

    private static byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, PeerV2Protocol.JsonOptions);

    private sealed class TamperingTransport(
        IPeerTransport inner,
        Func<string, PeerTransportResponse, PeerTransportResponse> tamper) : IPeerTransport
    {
        public PeerTransportKind Kind => inner.Kind;

        public async Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken)
        {
            Result<PeerTransportResponse, string> response = await inner.SendAsync(request, cancellationToken);
            return response.IsSuccess
                ? Result<PeerTransportResponse, string>.Success(tamper(request.Operation, response.Value))
                : response;
        }

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            inner.ProbeAsync(target, cancellationToken);
    }

    private sealed class ConditionalDropTransport(IPeerTransport inner, Func<bool> shouldDrop) : IPeerTransport
    {
        public PeerTransportKind Kind => inner.Kind;

        public Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken) =>
            shouldDrop()
                ? Task.FromResult(Result<PeerTransportResponse, string>.Failure("simulated unreachable peer"))
                : inner.SendAsync(request, cancellationToken);

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            inner.ProbeAsync(target, cancellationToken);
    }
}
