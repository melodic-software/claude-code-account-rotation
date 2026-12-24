using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace ClaudeCodeAccountRotation.App.Tests.Security;

public sealed class MeshListenHostTests
{
    private static readonly MachineId _callerMachine = MachineId.Parse("laptop-01").Value;
    private static readonly MachineId _serverMachine = MachineId.Parse("desktop-01").Value;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ConfigureKestrelListenersAndAllowedHostsWireConfiguredMeshEndpointWithoutWildcards()
    {
        MeshListenEndpoint ipv4 = MeshListenEndpoint.Parse("100.64.0.10:48212").Value;
        IReadOnlyList<IPEndPoint> ipv4Endpoints = MeshListenEndpoint.ResolveBindEndpoints(48211, ipv4);
        ipv4Endpoints.ShouldBe([new IPEndPoint(IPAddress.Parse("100.64.0.10"), 48212)]);

        MeshListenEndpoint ipv6 = MeshListenEndpoint.Parse("[fd7a:115c:a1e0::1]:48212").Value;
        IReadOnlyList<IPEndPoint> ipv6Endpoints = MeshListenEndpoint.ResolveBindEndpoints(48211, ipv6);
        ipv6Endpoints.ShouldBe([new IPEndPoint(IPAddress.Parse("fd7a:115c:a1e0::1"), 48212)]);

        MeshListenEndpoint dns = MeshListenEndpoint.Parse("desktop-01.tail.ts.net:48212").Value;
        IReadOnlyList<IPEndPoint> dnsEndpoints = MeshListenEndpoint.ResolveBindEndpoints(
            48211,
            dns,
            static _ => [IPAddress.Any, IPAddress.Parse("::ffff:0.0.0.0"), IPAddress.Parse("100.64.0.10")]);
        dnsEndpoints.ShouldBe([new IPEndPoint(IPAddress.Parse("100.64.0.10"), 48212)]);

        using var serverKeys = PeerKeyMaterial.Generate();
        using X509Certificate2 meshCert = serverKeys.CreateSelfSignedTlsCertificate(
            IPAddress.Parse("100.64.0.10"),
            null,
            new DateTimeOffset(2026, 12, 20, 5, 0, 0, TimeSpan.Zero));
        Should.Throw<InvalidOperationException>(() => MeshListenEndpoint.ConfigureKestrelListeners(new KestrelServerOptions(), 48211, ipv4));

        WebApplicationBuilder kestrelBuilder = WebApplication.CreateBuilder();
        kestrelBuilder.WebHost.ConfigureKestrel(kestrel => MeshListenEndpoint.ConfigureKestrelListeners(kestrel, 48211, ipv4, meshCert));
        await using WebApplication kestrelApp = kestrelBuilder.Build();
        Should.NotThrow(() => kestrelApp.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value);

        ClaudeCodeAccountRotationConfiguration config = ServerConfiguration("[fd7a:115c:a1e0::1]:48212");
        IReadOnlyList<string> allowedHosts = MeshListenEndpoint.BuildAllowedHosts(config);
        allowedHosts.ShouldContain("localhost");
        allowedHosts.ShouldContain("127.0.0.1");
        allowedHosts.ShouldContain("[::1]");
        allowedHosts.ShouldContain("[fd7a:115c:a1e0::1]");
    }

    [Theory]
    [InlineData("127.0.0.1:48211", 48211, "")]
    [InlineData("127.0.0.1:48212", 48211, "127.0.0.1:48212")]
    [InlineData("127.0.0.1:48211", 0, "127.0.0.1:48211")]
    [InlineData("[::1]:48211", 48211, "")]
    [InlineData("100.64.0.10:48211", 48211, "100.64.0.10:48211")]
    [InlineData("localhost:48211", 48211, "")]
    [InlineData("localhost:48212", 48211, "127.0.0.1:48212")]
    [InlineData("localhost:48211", 0, "127.0.0.1:48211")]
    [InlineData("desktop-01.tail.ts.net:48211", 48211, "100.64.0.10:48211")]
    [InlineData("desktop-01.tail.ts.net:48212", 48211, "127.0.0.1:48212,100.64.0.10:48212")]
    public void ResolveBindEndpointsSkipsOnlyLoopbackAddressesOnThePagePort(string meshListen, int pagePort, string expected)
    {
        IReadOnlyList<IPEndPoint> endpoints = MeshListenEndpoint.ResolveBindEndpoints(
            pagePort,
            MeshListenEndpoint.Parse(meshListen).Value,
            static _ => [IPAddress.Loopback, IPAddress.Parse("100.64.0.10")]);

        string.Join(',', endpoints).ShouldBe(expected);
    }

    [Fact]
    public async Task ConfiguredMeshHostAllowsPeerV2RoutesAndRejectsDashboardAndUnknownHosts()
    {
        using var serverKeys = PeerKeyMaterial.Generate();
        using var callerKeys = PeerKeyMaterial.Generate();
        await using AppFactory server = CreateMeshServer(serverKeys, callerKeys, "100.64.0.10:48212");
        using HttpClient client = server.CreateAnonymousClient();
        EcdsaEcdhPeerCrypto callerCrypto = PeerRequestAuthTests.CallerCrypto(callerKeys, serverKeys);

        using HttpRequestMessage meshPeer = PeerRequestAuthTests.BuildSignedGet(
            "/api/peer/dashboard",
            callerCrypto,
            server.Clock.GetUtcNow().ToUnixTimeSeconds(),
            "mesh-host-ok");
        meshPeer.Headers.Host = "100.64.0.10:48212";
        using HttpResponseMessage meshPeerResponse = await client.SendAsync(meshPeer, Token);
        meshPeerResponse.StatusCode.ShouldBe(HttpStatusCode.OK);

        using HttpRequestMessage meshRoot = new(HttpMethod.Get, new Uri("/", UriKind.Relative));
        meshRoot.Headers.Host = "100.64.0.10:48212";
        using HttpResponseMessage meshRootResponse = await client.SendAsync(meshRoot, Token);
        meshRootResponse.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using HttpRequestMessage meshDashboard = new(HttpMethod.Get, new Uri("/api/dashboard", UriKind.Relative));
        meshDashboard.Headers.Host = "100.64.0.10:48212";
        using HttpResponseMessage meshDashboardResponse = await client.SendAsync(meshDashboard, Token);
        meshDashboardResponse.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using HttpRequestMessage evilPeer = PeerRequestAuthTests.BuildSignedGet(
            "/api/peer/dashboard",
            callerCrypto,
            server.Clock.GetUtcNow().ToUnixTimeSeconds(),
            "evil-host-denied");
        evilPeer.Headers.Host = "evil.invalid:48212";
        using HttpResponseMessage evilPeerResponse = await client.SendAsync(evilPeer, Token);
        evilPeerResponse.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using HttpResponseMessage loopbackRootResponse = await client.GetAsync(new Uri("/", UriKind.Relative), Token);
        loopbackRootResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task LoopbackHostMiddlewareRejectsDashboardEvenWithSpoofedLoopbackHostOnMeshListener()
    {
        bool calledNext = false;
        LoopbackHostMiddleware middleware = new(_ =>
        {
            calledNext = true;
            return Task.CompletedTask;
        });

        ClaudeCodeAccountRotationConfiguration config = ServerConfiguration("100.64.0.10:48212");

        DefaultHttpContext dashboardOnMesh = new();
        dashboardOnMesh.Connection.LocalIpAddress = IPAddress.Parse("100.64.0.10");
        dashboardOnMesh.Connection.LocalPort = 48212;
        dashboardOnMesh.Request.Host = new HostString("localhost", 48211);
        dashboardOnMesh.Request.Path = "/api/dashboard";
        dashboardOnMesh.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(dashboardOnMesh, config);

        calledNext.ShouldBeFalse();
        dashboardOnMesh.Response.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);

        DefaultHttpContext peerOnMesh = new();
        peerOnMesh.Connection.LocalIpAddress = IPAddress.Parse("100.64.0.10");
        peerOnMesh.Connection.LocalPort = 48212;
        peerOnMesh.Request.Host = new HostString("100.64.0.10", 48212);
        peerOnMesh.Request.Path = "/api/peer/dashboard";

        await middleware.InvokeAsync(peerOnMesh, config);

        calledNext.ShouldBeTrue();
    }

    [Fact]
    public async Task DirectMeshHttpsTransportAcceptsMatchingSelfSignedSpkiAndRejectsMismatchedKey()
    {
        using var serverKeys = PeerKeyMaterial.Generate();
        using var callerKeys = PeerKeyMaterial.Generate();
        using var wrongKeys = PeerKeyMaterial.Generate();
        DateTimeOffset now = TimeProvider.System.GetUtcNow();
        using X509Certificate2 serverCert = serverKeys.CreateSelfSignedTlsCertificate(IPAddress.Loopback, null, now);

        byte[] serverSpki = Convert.FromBase64String(serverKeys.PublicBundle.SigningSpkiBase64);
        byte[] wrongSpki = Convert.FromBase64String(wrongKeys.PublicBundle.SigningSpkiBase64);
        DirectMeshHttpsTransport.ValidatePeerCertificate(
            serverCert,
            SslPolicyErrors.None,
            ReadOnlySpan<byte>.Empty).ShouldBeFalse();
        DirectMeshHttpsTransport.ValidatePeerCertificate(
            serverCert,
            SslPolicyErrors.None,
            wrongSpki).ShouldBeFalse();
        DirectMeshHttpsTransport.ValidatePeerCertificate(
            serverCert,
            SslPolicyErrors.None,
            serverSpki).ShouldBeTrue();
        DirectMeshHttpsTransport.ValidatePeerCertificate(
            null,
            SslPolicyErrors.RemoteCertificateChainErrors,
            serverSpki).ShouldBeFalse();

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.Listen(IPAddress.Loopback, 0, listenOptions => listenOptions.UseHttps(serverCert)));
        await using WebApplication app = builder.Build();
        string? capturedProtocolVersion = null;
        app.MapGet("/api/peer/dashboard", (HttpContext http) =>
        {
            capturedProtocolVersion = http.Request.Headers[PeerAuthHeaders.ProtocolVersionHeader].ToString();
            return Results.Json(new { ok = true });
        });
        await app.StartAsync(Token);
        try
        {
            string boundHttps = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()!
                .Addresses
                .Single(static address => address.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
            Uri baseUri = new(boundHttps.TrimEnd('/') + "/");

            Result<PeerTransportResponse, string> ok = await SendPinnedAsync(callerKeys, serverKeys, baseUri);
            ok.IsSuccess.ShouldBeTrue(ok.IsFailure ? ok.Error : null);
            ok.Value.StatusCode.ShouldBe(200);
            capturedProtocolVersion.ShouldBe(ProtocolVersion.Current.Value.ToString(CultureInfo.InvariantCulture));

            Result<PeerTransportResponse, string> rejected = await SendPinnedAsync(callerKeys, wrongKeys, baseUri);
            rejected.IsFailure.ShouldBeTrue();
        }
        finally
        {
            await app.StopAsync(Token);
        }
    }

    internal static ClaudeCodeAccountRotationConfiguration ServerConfiguration(string? meshListenAddress = null)
    {
        string tempRoot = Path.GetTempPath();
        return ConfigurationDefaults.ForUser(
            Path.Combine(tempRoot, "home"),
            Path.Combine(tempRoot, "appdata"),
            Path.Combine(tempRoot, "live")) with
        {
            Machine = new MachineConfiguration(_serverMachine, "Desktop", MachineRole.Primary, meshListenAddress),
        };
    }

    private static async Task<Result<PeerTransportResponse, string>> SendPinnedAsync(
        PeerKeyMaterial callerKeys,
        PeerKeyMaterial pinnedKeys,
        Uri baseUri)
    {
        using SocketsHttpHandler handler = DirectMeshHttpsTransport.CreatePrimaryHandler(
            Convert.FromBase64String(pinnedKeys.PublicBundle.SigningSpkiBase64));
        using HttpClient client = new(handler) { BaseAddress = baseUri };
        DirectMeshHttpsTransport transport = PeerRequestAuthTests.CreateTransport(callerKeys, pinnedKeys, client, TimeProvider.System);
        return await transport.SendAsync(
            new PeerTransportRequest(new TargetId(_serverMachine, SideName.Windows), "GET /api/peer/dashboard", ReadOnlyMemory<byte>.Empty, TimeProvider.System.GetUtcNow()),
            Token);
    }

    private static AppFactory CreateMeshServer(
        PeerKeyMaterial serverKeys,
        PeerKeyMaterial callerKeys,
        string meshListenAddress)
    {
        AppFactory server = new();
        server.EditConfiguration(raw =>
        {
            raw["machine"] = new JsonObject
            {
                ["id"] = _serverMachine.Value,
                ["label"] = "Desktop",
                ["role"] = "primary",
                ["meshListenAddress"] = meshListenAddress,
            };
            raw["remotePeers"] = new JsonArray(new JsonObject
            {
                ["machine"] = _callerMachine.Value,
                ["label"] = "Laptop",
                ["transport"] = "directMesh",
                ["baseUrl"] = "https://laptop.local/",
                ["pinnedPublicKey"] = callerKeys.PublicBundle.ToPinnedString(),
                ["scope"] = "singleSlotLeased",
                ["sides"] = new JsonArray(SideName.Windows.Value, SideName.Wsl.Value),
            });
        });

        RemotePeerConfiguration peer = new(
            _callerMachine,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://laptop.local/"), callerKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.SingleSlotLeased, [SideName.Windows, SideName.Wsl], RemotePeerPolicy.DefaultCommitBudget));
        server.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(serverKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([peer])));
        };
        return server;
    }
}
