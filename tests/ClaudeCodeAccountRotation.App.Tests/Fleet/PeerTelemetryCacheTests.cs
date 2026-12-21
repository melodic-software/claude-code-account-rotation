using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

public sealed class PeerTelemetryCacheTests : IDisposable
{
    private static readonly MachineId _desktop = MachineId.Parse("desktop-01").Value;
    private static readonly MachineId _laptop = MachineId.Parse("laptop-01").Value;
    private static readonly DateTimeOffset _now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task UpsertLoadRemoveAndNonBlockingMemoryReadsRoundTripCleanly()
    {
        using PeerTelemetryCache cache = new(_root);
        PeerTelemetrySnapshot snapshot = new(
            _desktop,
            "Desktop",
            Online: true,
            LastSeenAt: _now,
            LastSyncedAt: _now.AddSeconds(-5),
            LastSyncError: null,
            AppVersion: "3.9.0",
            Sides:
            [
                new PeerSideTelemetry("windows", Online: true, LiveAccount: "alice@example.com", AppVersion: "3.9.0"),
                new PeerSideTelemetry("wsl", Online: true, LiveAccount: "bob@example.com", AppVersion: "3.9.0"),
            ],
            LoggedInAccounts: ["alice@example.com", "bob@example.com"],
            StoredSecretAccounts:
            [
                new PeerStoredSecretSummary("alice@example.com", HasConsoleApiKey: true, HasAdminKey: false, HasCiToken: true),
            ],
            ApiKeyAutoRotation: new PeerApiKeyAutoRotationSummary(Enabled: true, PollIntervalMinutes: 30, LastRunAt: _now.AddMinutes(-10)));

        Result<Unit, string> saved = await cache.UpsertAsync(snapshot, Token);
        saved.IsSuccess.ShouldBeTrue();
        cache.TryGet(_desktop).ShouldNotBeNull();
        cache.SnapshotAll().ShouldHaveSingleItem().Label.ShouldBe("Desktop");
        File.Exists(cache.CachePath).ShouldBeTrue();
        Path.GetFileName(cache.CachePath).ShouldBe(PeerTelemetryCache.FileName);

        using PeerTelemetryCache reloaded = new(_root);
        IReadOnlyList<PeerTelemetrySnapshot> loaded = await reloaded.LoadAsync(Token);
        PeerTelemetrySnapshot roundTripped = loaded.ShouldHaveSingleItem();
        roundTripped.MachineId.ShouldBe(_desktop);
        roundTripped.Label.ShouldBe("Desktop");
        roundTripped.Online.ShouldBeTrue();
        roundTripped.LastSeenAt.ShouldBe(_now);
        roundTripped.LastSyncedAt.ShouldBe(_now.AddSeconds(-5));
        roundTripped.AppVersion.ShouldBe("3.9.0");
        roundTripped.Sides.Count.ShouldBe(2);
        roundTripped.LoggedInAccounts.ShouldBe(["alice@example.com", "bob@example.com"]);
        roundTripped.StoredSecretAccounts.ShouldHaveSingleItem().HasConsoleApiKey.ShouldBeTrue();
        roundTripped.ApiKeyAutoRotation!.Enabled.ShouldBeTrue();
        roundTripped.ApiKeyAutoRotation.PollIntervalMinutes.ShouldBe(30);

        await reloaded.RemoveAsync(_desktop, Token);
        reloaded.TryGet(_desktop).ShouldBeNull();
        reloaded.SnapshotAll().ShouldBeEmpty();
    }

    [Fact]
    public async Task SecretLeaksAreRejectedOnUpsertAndLoadAndSanitizerRedactsErrorMessages()
    {
        using PeerTelemetryCache cache = new(_root);
        string syntheticOAuthToken = string.Concat("sk-ant-", "oat01-", "synthetic-test-value");
        string syntheticApiKey = string.Concat("sk-ant-", "api03-", "synthetic-test-value");

        PeerTelemetrySnapshot leaky = new(
            _desktop,
            "Desktop",
            Online: false,
            LastSeenAt: _now,
            LastSyncedAt: null,
            LastSyncError: "auth failed with " + syntheticOAuthToken,
            AppVersion: "3.9.0",
            Sides: [],
            LoggedInAccounts: [],
            StoredSecretAccounts: [],
            ApiKeyAutoRotation: null);

        Result<Unit, string> rejected = await cache.UpsertAsync(leaky, Token);
        rejected.IsFailure.ShouldBeTrue();
        cache.TryGet(_desktop).ShouldBeNull();
        File.Exists(cache.CachePath).ShouldBeFalse();

        PeerPayloadSanitizer.SanitizeErrorMessage("token=" + syntheticApiKey).ShouldBe("[redacted error message]");
        PeerPayloadSanitizer.SanitizeErrorMessage("  peer timed out  ").ShouldBe("peer timed out");
        PeerPayloadSanitizer.ContainsForbiddenSecretKey(new JsonObject { ["refreshToken"] = "abc" }).ShouldBeTrue();
        PeerPayloadSanitizer.ContainsForbiddenSecretKey(new JsonObject { ["nested"] = new JsonObject { ["signingPkcs8"] = "xyz" } }).ShouldBeTrue();

        Directory.CreateDirectory(Path.GetDirectoryName(cache.CachePath)!);
        await File.WriteAllTextAsync(
            cache.CachePath,
            """{"peers":[{"machineId":"desktop-01","label":"Desktop","online":true,"accessToken":"leaked"}]}""",
            Token);

        (await cache.LoadAsync(Token)).ShouldBeEmpty();
    }

    [Fact]
    public async Task CorruptTelemetryFileLoadsAsEmptyWithoutThrowing()
    {
        using PeerTelemetryCache cache = new(_root);
        Directory.CreateDirectory(Path.GetDirectoryName(cache.CachePath)!);
        await File.WriteAllTextAsync(cache.CachePath, "{ not valid json", Token);

        (await cache.LoadAsync(Token)).ShouldBeEmpty();
    }

    [Fact]
    public async Task PeerNodeWithOfflineRemotePeerOperatesLocallyWithZero503Lockouts()
    {
        using var localKeys = PeerKeyMaterial.Generate();
        using var remoteKeys = PeerKeyMaterial.Generate();
        await using AppFactory laptop = new();
        laptop.ConfigureMachine(_laptop, "Laptop", MachineRole.Peer);

        RemotePeerConfiguration unreachableDesktop = new(
            _desktop,
            "Desktop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://127.0.0.1:1/"), remoteKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows, SideName.Wsl], RemotePeerPolicy.DefaultCommitBudget));
        laptop.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(localKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([unreachableDesktop])));
        };

        using HttpClient client = laptop.CreateMutatingClient();

        (await client.GetAsync(new Uri("/api/dashboard", UriKind.Relative), Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PostAsJsonAsync(new Uri("/api/accounts", UriKind.Relative), new { email = "alice@example.com", alias = "Offline" }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PatchAsJsonAsync(new Uri("/api/accounts/alice@example.com", UriKind.Relative), new { notes = "edited-offline" }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PostAsync(new Uri("/api/refresh", UriKind.Relative), content: null, Token))
            .StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task PeerV2ControlPlaneRoutesWorkOnPeerNodesWithoutEdgeConflict()
    {
        using var serverKeys = PeerKeyMaterial.Generate();
        using var callerKeys = PeerKeyMaterial.Generate();
        await using AppFactory peerServer = new();
        peerServer.ConfigureMachine(_desktop, "Desktop", MachineRole.Peer);
        RemotePeerConfiguration callerPeer = new(
            _laptop,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://laptop.local/"), callerKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows, SideName.Wsl], RemotePeerPolicy.DefaultCommitBudget));
        peerServer.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(serverKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([callerPeer])));
        };

        using HttpClient http = peerServer.CreateAnonymousClient();
        RemotePeerRegistry callerRegistry = new([new RemotePeerConfiguration(
            _desktop,
            "Desktop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, http.BaseAddress!, serverKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows], RemotePeerPolicy.DefaultCommitBudget))]);
        EcdsaEcdhPeerCrypto callerCrypto = new(callerKeys, callerRegistry.PinnedBundles());
        DirectMeshHttpsTransport transport = new(callerCrypto, http, callerRegistry, peerServer.Clock);

        Result<PeerTransportResponse, string> fleetDash = await transport.SendAsync(
            new PeerTransportRequest(new TargetId(_desktop, SideName.Windows), "GET /api/peer/v2/fleet-dashboard", ReadOnlyMemory<byte>.Empty, peerServer.Clock.GetUtcNow()),
            Token);
        fleetDash.IsSuccess.ShouldBeTrue();
        fleetDash.Value.StatusCode.ShouldBe(200);

        Result<PeerTransportResponse, string> rolesCheck = await transport.SendAsync(
            new PeerTransportRequest(new TargetId(_desktop, SideName.Windows), "POST /api/peer/v2/roles/check", "{}"u8.ToArray(), peerServer.Clock.GetUtcNow()),
            Token);
        rolesCheck.IsSuccess.ShouldBeTrue();
        rolesCheck.Value.StatusCode.ShouldBe(400);
    }
}
