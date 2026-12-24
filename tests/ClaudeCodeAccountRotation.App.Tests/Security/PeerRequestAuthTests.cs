using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Security;

public sealed class PeerRequestAuthTests
{
    private static readonly MachineId _callerMachine = MachineId.Parse("laptop-01").Value;
    private static readonly MachineId _serverMachine = MachineId.Parse("desktop-01").Value;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ValidSignedRequestSucceedsAndNeverLogsSecrets()
    {
        using var serverKeys = PeerKeyMaterial.Generate();
        using var callerKeys = PeerKeyMaterial.Generate();
        await using AppFactory server = CreatePeerServer(serverKeys, callerKeys, PeerScope.SingleSlotLeased);

        using HttpClient http = server.CreateAnonymousClient();
        DirectMeshHttpsTransport transport = CreateTransport(callerKeys, serverKeys, http, server.Clock);

        Result<PeerTransportResponse, string> response = await transport.SendAsync(
            new PeerTransportRequest(new TargetId(_serverMachine, SideName.Windows), "GET /api/peer/dashboard", ReadOnlyMemory<byte>.Empty, server.Clock.GetUtcNow()),
            Token);

        response.IsSuccess.ShouldBeTrue(response.IsFailure ? response.Error : null);
        response.Value.StatusCode.ShouldBe(200);
        JsonObject body = JsonNode.Parse(response.Value.Payload.Span)!.AsObject();
        body["protocolVersion"]!.GetValue<int>().ShouldBe(ProtocolVersion.Current.Value);
        (byte[] signingPkcs8, byte[] encryptionPkcs8) = serverKeys.ExportPkcs8();
        string signingB64 = Convert.ToBase64String(signingPkcs8);
        string encryptionB64 = Convert.ToBase64String(encryptionPkcs8);
        server.Logs.Lines.ShouldNotContain(line => line.Contains(signingB64, StringComparison.Ordinal) || line.Contains(encryptionB64, StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingOrInvalidSignatureReturns401()
    {
        using var serverKeys = PeerKeyMaterial.Generate();
        using var callerKeys = PeerKeyMaterial.Generate();
        await using AppFactory server = CreatePeerServer(serverKeys, callerKeys, PeerScope.FullOperator);
        using HttpClient client = server.CreateAnonymousClient();

        using HttpResponseMessage unsignedResponse = await client.GetAsync(new Uri("/api/peer/dashboard", UriKind.Relative), Token);
        unsignedResponse.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using HttpRequestMessage badSig = new(HttpMethod.Get, new Uri("/api/peer/dashboard", UriKind.Relative));
        badSig.Headers.Add(PeerAuthHeaders.PeerKey, callerKeys.PublicBundle.KeyId);
        badSig.Headers.Add(PeerAuthHeaders.Timestamp, server.Clock.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        badSig.Headers.Add(PeerAuthHeaders.Nonce, "nonce-bad-sig");
        badSig.Headers.Add(PeerAuthHeaders.Target, _serverMachine.Value);
        badSig.Headers.Add(PeerAuthHeaders.Signature, Convert.ToBase64String(new byte[64]));
        badSig.Headers.Add(PeerAuthHeaders.ProtocolVersionHeader, ProtocolVersion.Current.Value.ToString(CultureInfo.InvariantCulture));
        using HttpResponseMessage badSigResponse = await client.SendAsync(badSig, Token);
        badSigResponse.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task UnmappedPeerV2RouteRejectsUnsignedRequestWith401BeforeRouting()
    {
        using var serverKeys = PeerKeyMaterial.Generate();
        using var callerKeys = PeerKeyMaterial.Generate();
        await using AppFactory server = CreatePeerServer(serverKeys, callerKeys, PeerScope.FullOperator);
        using HttpClient client = server.CreateAnonymousClient();

        using HttpResponseMessage response = await client.GetAsync(new Uri("/api/peer/nonexistent-route", UriKind.Relative), Token);
        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ReplayedNonceIsRejectedWith401()
    {
        using var serverKeys = PeerKeyMaterial.Generate();
        using var callerKeys = PeerKeyMaterial.Generate();
        await using AppFactory server = CreatePeerServer(serverKeys, callerKeys, PeerScope.SingleSlotLeased);
        using HttpClient client = server.CreateAnonymousClient();
        EcdsaEcdhPeerCrypto callerCrypto = new(callerKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_serverMachine] = serverKeys.PublicBundle });

        long ts = server.Clock.GetUtcNow().ToUnixTimeSeconds();
        using HttpRequestMessage first = BuildSignedGet("/api/peer/dashboard", callerCrypto, ts, "fixed-nonce-1");
        using HttpRequestMessage replay = BuildSignedGet("/api/peer/dashboard", callerCrypto, ts, "fixed-nonce-1");

        (await client.SendAsync(first, Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.SendAsync(replay, Token)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData(-121)]
    [InlineData(121)]
    public async Task TimestampOutsideClockSkewIsRejectedWith401(long offsetSeconds)
    {
        using var serverKeys = PeerKeyMaterial.Generate();
        using var callerKeys = PeerKeyMaterial.Generate();
        await using AppFactory server = CreatePeerServer(serverKeys, callerKeys, PeerScope.SingleSlotLeased);
        using HttpClient client = server.CreateAnonymousClient();
        EcdsaEcdhPeerCrypto callerCrypto = new(callerKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_serverMachine] = serverKeys.PublicBundle });

        long ts = server.Clock.GetUtcNow().ToUnixTimeSeconds() + offsetSeconds;
        using HttpRequestMessage request = BuildSignedGet("/api/peer/dashboard", callerCrypto, ts, "skew-nonce-" + offsetSeconds);

        (await client.SendAsync(request, Token)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task OutOfRangeTimestampReturns401RatherThan500()
    {
        using var serverKeys = PeerKeyMaterial.Generate();
        using var callerKeys = PeerKeyMaterial.Generate();
        await using AppFactory server = CreatePeerServer(serverKeys, callerKeys, PeerScope.SingleSlotLeased);
        using HttpClient client = server.CreateAnonymousClient();

        using HttpRequestMessage request = new(HttpMethod.Get, new Uri("/api/peer/dashboard", UriKind.Relative));
        request.Headers.Add(PeerAuthHeaders.PeerKey, callerKeys.PublicBundle.KeyId);
        request.Headers.Add(PeerAuthHeaders.Timestamp, "999999999999999");
        request.Headers.Add(PeerAuthHeaders.Nonce, "huge-ts-nonce");
        request.Headers.Add(PeerAuthHeaders.Target, _serverMachine.Value);
        request.Headers.Add(PeerAuthHeaders.Signature, Convert.ToBase64String(new byte[64]));
        request.Headers.Add(PeerAuthHeaders.ProtocolVersionHeader, ProtocolVersion.Current.Value.ToString(CultureInfo.InvariantCulture));

        using HttpResponseMessage response = await client.SendAsync(request, Token);
        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task OversizedPeerRequestBodyIsRejectedWith413BeforeBuffering()
    {
        using var serverKeys = PeerKeyMaterial.Generate();
        using var callerKeys = PeerKeyMaterial.Generate();
        await using AppFactory server = CreatePeerServer(serverKeys, callerKeys, PeerScope.SingleSlotLeased);
        using HttpClient client = server.CreateAnonymousClient();

        byte[] oversized = new byte[PeerRequestAuthenticator.MaxBodyBytes + 1024];
        using HttpRequestMessage request = new(HttpMethod.Post, new Uri("/api/peer/import", UriKind.Relative))
        {
            Content = new ByteArrayContent(oversized),
        };
        request.Headers.Add(PeerAuthHeaders.PeerKey, callerKeys.PublicBundle.KeyId);
        request.Headers.Add(PeerAuthHeaders.Timestamp, server.Clock.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        request.Headers.Add(PeerAuthHeaders.Nonce, "oversized-nonce");
        request.Headers.Add(PeerAuthHeaders.Target, _serverMachine.Value);
        request.Headers.Add(PeerAuthHeaders.Signature, Convert.ToBase64String(new byte[64]));
        request.Headers.Add(PeerAuthHeaders.ProtocolVersionHeader, ProtocolVersion.Current.Value.ToString(CultureInfo.InvariantCulture));

        using HttpResponseMessage response = await client.SendAsync(request, Token);
        response.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task SingleSlotLeasedScopeIsForbiddenFromRosterDrainAndCiSecrets()
    {
        using var serverKeys = PeerKeyMaterial.Generate();
        using var callerKeys = PeerKeyMaterial.Generate();
        await using AppFactory server = CreatePeerServer(serverKeys, callerKeys, PeerScope.SingleSlotLeased);
        using HttpClient http = server.CreateAnonymousClient();
        DirectMeshHttpsTransport transport = CreateTransport(callerKeys, serverKeys, http, server.Clock);
        TargetId target = new(_serverMachine, SideName.Windows);

        (await transport.SendAsync(new PeerTransportRequest(target, "GET /api/peer/dashboard", ReadOnlyMemory<byte>.Empty, server.Clock.GetUtcNow()), Token))
            .Value.StatusCode.ShouldBe(200);
        (await transport.SendAsync(new PeerTransportRequest(target, "GET /api/peer/roster", ReadOnlyMemory<byte>.Empty, server.Clock.GetUtcNow()), Token))
            .Value.StatusCode.ShouldBe(403);
        (await transport.SendAsync(new PeerTransportRequest(target, "POST /api/peer/drain/prepare", ReadOnlyMemory<byte>.Empty, server.Clock.GetUtcNow()), Token))
            .Value.StatusCode.ShouldBe(403);
        (await transport.SendAsync(new PeerTransportRequest(target, "POST /api/peer/ci-secrets/check", ReadOnlyMemory<byte>.Empty, server.Clock.GetUtcNow()), Token))
            .Value.StatusCode.ShouldBe(403);
    }

    [Fact]
    public async Task ReadOnlyTelemetryScopeCanReadRosterButIsForbiddenFromSlotExchangeDrainAndCiSecrets()
    {
        using var serverKeys = PeerKeyMaterial.Generate();
        using var callerKeys = PeerKeyMaterial.Generate();
        await using AppFactory server = CreatePeerServer(serverKeys, callerKeys, PeerScope.ReadOnlyTelemetry);
        using HttpClient http = server.CreateAnonymousClient();
        DirectMeshHttpsTransport transport = CreateTransport(callerKeys, serverKeys, http, server.Clock);
        TargetId target = new(_serverMachine, SideName.Windows);

        (await transport.SendAsync(new PeerTransportRequest(target, "GET /api/peer/dashboard", ReadOnlyMemory<byte>.Empty, server.Clock.GetUtcNow()), Token))
            .Value.StatusCode.ShouldBe(200);
        (await transport.SendAsync(new PeerTransportRequest(target, "GET /api/peer/roster", ReadOnlyMemory<byte>.Empty, server.Clock.GetUtcNow()), Token))
            .Value.StatusCode.ShouldBe(200);
        (await transport.SendAsync(new PeerTransportRequest(target, "POST /api/peer/import", "{}"u8.ToArray(), server.Clock.GetUtcNow()), Token))
            .Value.StatusCode.ShouldBe(403);
        (await transport.SendAsync(new PeerTransportRequest(target, "POST /api/peer/drain/prepare", ReadOnlyMemory<byte>.Empty, server.Clock.GetUtcNow()), Token))
            .Value.StatusCode.ShouldBe(403);
        (await transport.SendAsync(new PeerTransportRequest(target, "POST /api/peer/ci-secrets/check", ReadOnlyMemory<byte>.Empty, server.Clock.GetUtcNow()), Token))
            .Value.StatusCode.ShouldBe(403);
    }

    [Fact]
    public async Task FullOperatorScopeCanAccessControlPlaneAndCiSecretsRoutes()
    {
        using var serverKeys = PeerKeyMaterial.Generate();
        using var callerKeys = PeerKeyMaterial.Generate();
        await using AppFactory server = CreatePeerServer(serverKeys, callerKeys, PeerScope.FullOperator);
        using HttpClient http = server.CreateAnonymousClient();
        DirectMeshHttpsTransport transport = CreateTransport(callerKeys, serverKeys, http, server.Clock);
        TargetId target = new(_serverMachine, SideName.Windows);

        (await transport.SendAsync(new PeerTransportRequest(target, "POST /api/peer/ci-secrets/check", ReadOnlyMemory<byte>.Empty, server.Clock.GetUtcNow()), Token))
            .Value.StatusCode.ShouldBe(200);
    }

    [Fact]
    public void SyncAndPullParkedFamilyCapabilitiesEnforceLeastPrivilegeScopes()
    {
        PeerRequestAuthenticator.IsPermitted(PeerScope.FullOperator, PeerCapability.SyncRead).ShouldBeTrue();
        PeerRequestAuthenticator.IsPermitted(PeerScope.ReadOnlyTelemetry, PeerCapability.SyncRead).ShouldBeTrue();
        PeerRequestAuthenticator.IsPermitted(PeerScope.SingleSlotLeased, PeerCapability.SyncRead).ShouldBeFalse();
        PeerRequestAuthenticator.IsPermitted(PeerScope.LocalWsl, PeerCapability.SyncRead).ShouldBeFalse();

        PeerRequestAuthenticator.IsPermitted(PeerScope.FullOperator, PeerCapability.SyncWrite).ShouldBeTrue();
        PeerRequestAuthenticator.IsPermitted(PeerScope.ReadOnlyTelemetry, PeerCapability.SyncWrite).ShouldBeFalse();
        PeerRequestAuthenticator.IsPermitted(PeerScope.SingleSlotLeased, PeerCapability.SyncWrite).ShouldBeFalse();
        PeerRequestAuthenticator.IsPermitted(PeerScope.LocalWsl, PeerCapability.SyncWrite).ShouldBeFalse();

        PeerRequestAuthenticator.IsPermitted(PeerScope.FullOperator, PeerCapability.PullParkedFamily).ShouldBeTrue();
        PeerRequestAuthenticator.IsPermitted(PeerScope.ReadOnlyTelemetry, PeerCapability.PullParkedFamily).ShouldBeFalse();
        PeerRequestAuthenticator.IsPermitted(PeerScope.SingleSlotLeased, PeerCapability.PullParkedFamily).ShouldBeFalse();
        PeerRequestAuthenticator.IsPermitted(PeerScope.LocalWsl, PeerCapability.PullParkedFamily).ShouldBeFalse();
    }

    [Fact]
    public async Task RequestSignedForLaptop01IsRejectedByLaptop02AndMissingTargetReturns401()
    {
        using var laptopOneKeys = PeerKeyMaterial.Generate();
        using var laptopTwoKeys = PeerKeyMaterial.Generate();
        using var callerKeys = PeerKeyMaterial.Generate();
        MachineId laptopOne = MachineId.Parse("laptop-01").Value;
        MachineId laptopTwo = MachineId.Parse("laptop-02").Value;
        MachineId desktop = MachineId.Parse("desktop-01").Value;

        await using AppFactory targetTwo = CreatePeerServer(laptopTwoKeys, callerKeys, PeerScope.FullOperator, laptopTwo, desktop);
        using HttpClient client = targetTwo.CreateAnonymousClient();
        EcdsaEcdhPeerCrypto callerCrypto = new(callerKeys, new Dictionary<MachineId, PeerPublicKeyBundle>
        {
            [laptopOne] = laptopOneKeys.PublicBundle,
            [laptopTwo] = laptopTwoKeys.PublicBundle,
        });

        long ts = targetTwo.Clock.GetUtcNow().ToUnixTimeSeconds();
        using HttpRequestMessage signedForOne = BuildSignedGet("/api/peer/dashboard", callerCrypto, ts, "aud-nonce-1", laptopOne.Value);
        (await client.SendAsync(signedForOne, Token)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using HttpRequestMessage rewrittenHeader = BuildSignedGet("/api/peer/dashboard", callerCrypto, ts, "aud-nonce-2", laptopOne.Value);
        rewrittenHeader.Headers.Remove(PeerAuthHeaders.Target);
        rewrittenHeader.Headers.Add(PeerAuthHeaders.Target, laptopTwo.Value);
        (await client.SendAsync(rewrittenHeader, Token)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using HttpRequestMessage missingTarget = BuildSignedGet("/api/peer/dashboard", callerCrypto, ts, "aud-nonce-3", laptopTwo.Value);
        missingTarget.Headers.Remove(PeerAuthHeaders.Target);
        (await client.SendAsync(missingTarget, Token)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using HttpRequestMessage signedForTwo = BuildSignedGet("/api/peer/dashboard", callerCrypto, ts, "aud-nonce-4", laptopTwo.Value);
        (await client.SendAsync(signedForTwo, Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task MissingProtocolVersionHeaderReturns426AndMalformedReturns400()
    {
        using var serverKeys = PeerKeyMaterial.Generate();
        using var callerKeys = PeerKeyMaterial.Generate();
        await using AppFactory server = CreatePeerServer(serverKeys, callerKeys, PeerScope.SingleSlotLeased);
        using HttpClient client = server.CreateAnonymousClient();
        EcdsaEcdhPeerCrypto callerCrypto = new(callerKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_serverMachine] = serverKeys.PublicBundle });
        long ts = server.Clock.GetUtcNow().ToUnixTimeSeconds();

        using HttpRequestMessage missingVersion = BuildSignedGet("/api/peer/dashboard", callerCrypto, ts, "ver-missing");
        missingVersion.Headers.Remove(PeerAuthHeaders.ProtocolVersionHeader);
        using HttpResponseMessage missingResponse = await client.SendAsync(missingVersion, Token);
        missingResponse.StatusCode.ShouldBe(HttpStatusCode.UpgradeRequired);
        JsonObject missingBody = JsonNode.Parse(await missingResponse.Content.ReadAsStringAsync(Token))!.AsObject();
        missingBody["error"]!.GetValue<string>().ShouldContain(PeerAuthHeaders.ProtocolVersionHeader);

        string[] malformedValues = ["abc", "0", "-1", "+2"];
        for (int index = 0; index < malformedValues.Length; index++)
        {
            using HttpRequestMessage malformed = BuildSignedGet("/api/peer/dashboard", callerCrypto, ts, "ver-malformed-" + index);
            malformed.Headers.Remove(PeerAuthHeaders.ProtocolVersionHeader);
            malformed.Headers.Add(PeerAuthHeaders.ProtocolVersionHeader, malformedValues[index]);
            using HttpResponseMessage malformedResponse = await client.SendAsync(malformed, Token);
            malformedResponse.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        using HttpRequestMessage duplicate = BuildSignedGet("/api/peer/dashboard", callerCrypto, ts, "ver-dup");
        duplicate.Headers.Add(PeerAuthHeaders.ProtocolVersionHeader, ProtocolVersion.Current.Value.ToString(CultureInfo.InvariantCulture));
        using HttpResponseMessage duplicateResponse = await client.SendAsync(duplicate, Token);
        duplicateResponse.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("3")]
    [InlineData("99")]
    public async Task UnsupportedProtocolVersionHeaderReturns426(string unsupportedVersion)
    {
        using var serverKeys = PeerKeyMaterial.Generate();
        using var callerKeys = PeerKeyMaterial.Generate();
        await using AppFactory server = CreatePeerServer(serverKeys, callerKeys, PeerScope.SingleSlotLeased);
        using HttpClient client = server.CreateAnonymousClient();
        EcdsaEcdhPeerCrypto callerCrypto = new(callerKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [_serverMachine] = serverKeys.PublicBundle });
        long ts = server.Clock.GetUtcNow().ToUnixTimeSeconds();

        using HttpRequestMessage request = BuildSignedGet("/api/peer/dashboard", callerCrypto, ts, "ver-unsupported-" + unsupportedVersion);
        request.Headers.Remove(PeerAuthHeaders.ProtocolVersionHeader);
        request.Headers.Add(PeerAuthHeaders.ProtocolVersionHeader, unsupportedVersion);

        using HttpResponseMessage response = await client.SendAsync(request, Token);
        response.StatusCode.ShouldBe(HttpStatusCode.UpgradeRequired);
        JsonObject body = JsonNode.Parse(await response.Content.ReadAsStringAsync(Token))!.AsObject();
        body["error"]!.GetValue<string>().ShouldContain("v" + unsupportedVersion);
        body["error"]!.GetValue<string>().ShouldContain(ProtocolVersion.Current.ToString());
    }

    [Fact]
    public async Task BodyReadReturns413OnChunkedOverflowAnd400OnStreamIoFailure()
    {
        using var serverKeys = PeerKeyMaterial.Generate();
        using var callerKeys = PeerKeyMaterial.Generate();
        RemotePeerConfiguration peer = new(
            _callerMachine,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://laptop.local/"), callerKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows], RemotePeerPolicy.DefaultCommitBudget));
        RemotePeerRegistry registry = new([peer]);
        EcdsaEcdhPeerCrypto serverCrypto = new(serverKeys, registry.PinnedBundles());
        TestClock clock = new(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        string tempRoot = Path.GetTempPath();
        ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForUser(
            Path.Combine(tempRoot, "home"),
            Path.Combine(tempRoot, "appdata"),
            Path.Combine(tempRoot, "live")) with
        {
            Machine = new MachineConfiguration(_serverMachine, "Desktop", MachineRole.Primary),
        };
        PeerRequestAuthenticator authenticator = new(serverCrypto, new PeerNonceReplayCache(), registry, clock, config);

        DefaultHttpContext chunkedOverflow = BuildAuthContext(
            callerKeys.PublicBundle.KeyId,
            clock.GetUtcNow().ToUnixTimeSeconds(),
            "chunked-overflow",
            new MemoryStream(new byte[PeerRequestAuthenticator.MaxBodyBytes + 512]));
        Result<AuthenticatedPeerContext, (int StatusCode, string Error)> overflowResult =
            await authenticator.AuthenticateAsync(chunkedOverflow, PeerCapability.ExchangeSingleSlot, Token);
        overflowResult.IsFailure.ShouldBeTrue();
        overflowResult.Error.StatusCode.ShouldBe(StatusCodes.Status413PayloadTooLarge);

        DefaultHttpContext brokenStream = BuildAuthContext(
            callerKeys.PublicBundle.KeyId,
            clock.GetUtcNow().ToUnixTimeSeconds(),
            "broken-io",
            new ThrowingReadStream());
        Result<AuthenticatedPeerContext, (int StatusCode, string Error)> ioResult =
            await authenticator.AuthenticateAsync(brokenStream, PeerCapability.ExchangeSingleSlot, Token);
        ioResult.IsFailure.ShouldBeTrue();
        ioResult.Error.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
    }

    internal static AppFactory CreatePeerServer(
        PeerKeyMaterial serverKeys,
        PeerKeyMaterial callerKeys,
        PeerScope callerScope,
        MachineId? serverMachine = null,
        MachineId? callerMachine = null)
    {
        AppFactory server = new();
        server.ConfigureMachine(serverMachine ?? _serverMachine, "Server", MachineRole.Primary);
        RemotePeerConfiguration peer = new(
            callerMachine ?? _callerMachine,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://laptop.local/"), callerKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(callerScope, [SideName.Windows, SideName.Wsl, PeerV2ImportHandler.LocalSideName], RemotePeerPolicy.DefaultCommitBudget));
        server.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(serverKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([peer])));
        };
        return server;
    }

    internal static DirectMeshHttpsTransport CreateTransport(
        PeerKeyMaterial callerKeys,
        PeerKeyMaterial serverKeys,
        HttpClient client,
        TimeProvider clock)
    {
        RemotePeerConfiguration serverPeer = new(
            _serverMachine,
            "Desktop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, client.BaseAddress!, serverKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows, SideName.Wsl], RemotePeerPolicy.DefaultCommitBudget));
        RemotePeerRegistry registry = new([serverPeer]);
        EcdsaEcdhPeerCrypto crypto = new(callerKeys, registry.PinnedBundles());
        return new DirectMeshHttpsTransport(crypto, client, registry, clock);
    }

    private static HttpRequestMessage BuildSignedGet(
        string path,
        EcdsaEcdhPeerCrypto crypto,
        long timestampUnixSeconds,
        string nonce,
        string? targetMachine = null)
    {
        string target = targetMachine ?? _serverMachine.Value;
        string bodyHash = SignedRequestCanonicalizer.HashBodySha256Hex([]);
        ReadOnlyMemory<byte> canonical = SignedRequestCanonicalizer.Build(new CanonicalRequestInput
        {
            Method = "GET",
            PathAndQuery = path,
            BodySha256Hex = bodyHash,
            TimestampUnixSeconds = timestampUnixSeconds,
            Nonce = nonce,
            TargetMachine = target,
        }).Value;
        PeerSignature signature = crypto.Sign(canonical).Value;

        HttpRequestMessage request = new(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Add(PeerAuthHeaders.PeerKey, signature.KeyId);
        request.Headers.Add(PeerAuthHeaders.Timestamp, timestampUnixSeconds.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add(PeerAuthHeaders.Nonce, nonce);
        request.Headers.Add(PeerAuthHeaders.Target, target);
        request.Headers.Add(PeerAuthHeaders.Signature, Convert.ToBase64String(signature.Signature.Span));
        request.Headers.Add(PeerAuthHeaders.ProtocolVersionHeader, ProtocolVersion.Current.Value.ToString(CultureInfo.InvariantCulture));
        return request;
    }

    private static DefaultHttpContext BuildAuthContext(string keyId, long timestamp, string nonce, Stream body)
    {
        DefaultHttpContext context = new();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/api/peer/import";
        context.Request.Body = body;
        context.Request.Headers[PeerAuthHeaders.PeerKey] = keyId;
        context.Request.Headers[PeerAuthHeaders.Timestamp] = timestamp.ToString(CultureInfo.InvariantCulture);
        context.Request.Headers[PeerAuthHeaders.Nonce] = nonce;
        context.Request.Headers[PeerAuthHeaders.Target] = _serverMachine.Value;
        context.Request.Headers[PeerAuthHeaders.Signature] = Convert.ToBase64String(new byte[64]);
        context.Request.Headers[PeerAuthHeaders.ProtocolVersionHeader] = ProtocolVersion.Current.Value.ToString(CultureInfo.InvariantCulture);
        return context;
    }

    private sealed class ThrowingReadStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("simulated stream truncation");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("simulated stream truncation"));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
