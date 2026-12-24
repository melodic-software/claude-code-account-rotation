using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ClaudeCodeAccountRotation.App.Adapters.Http;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Adapters.Peers;

/// <summary>
/// Direct HTTPS mesh transport implementing <see cref="IPeerTransport"/>.
/// Signs every request over canonical bytes with <see cref="IPeerCrypto"/>
/// and never follows HTTP redirects.
/// </summary>
internal sealed class DirectMeshHttpsTransport : IPeerTransport
{
    public static readonly TimeSpan SyncProbeTimeout = RemotePeerHttpClientPool.SyncProbeTimeout;

    private readonly IPeerCrypto _crypto;
    private readonly Func<RemotePeerConfiguration, PeerClientTimeoutProfile, Result<HttpClient, string>> _clientForPeer;
    private readonly RemotePeerRegistry _peers;
    private readonly TimeProvider _clock;

    public DirectMeshHttpsTransport(
        IPeerCrypto crypto,
        HttpClient client,
        RemotePeerRegistry peers,
        TimeProvider clock)
        : this(crypto, CreateFixedClientAccessor(client), peers, clock, useProfileSelector: true)
    {
    }

    public DirectMeshHttpsTransport(
        IPeerCrypto crypto,
        Func<MachineId, HttpClient> clientForMachine,
        RemotePeerRegistry peers,
        TimeProvider clock)
        : this(crypto, WrapClientAccessor(clientForMachine), peers, clock, useProfileSelector: true)
    {
    }

    public DirectMeshHttpsTransport(
        IPeerCrypto crypto,
        Func<RemotePeerConfiguration, bool, Result<HttpClient, string>> clientForPeer,
        RemotePeerRegistry peers,
        TimeProvider clock)
        : this(
            crypto,
            (RemotePeerConfiguration peer, PeerClientTimeoutProfile profile) => clientForPeer(peer, profile == PeerClientTimeoutProfile.SyncProbe),
            peers,
            clock,
            useProfileSelector: true)
    {
        ArgumentNullException.ThrowIfNull(clientForPeer);
    }

    internal static DirectMeshHttpsTransport WithTimeoutProfiles(
        IPeerCrypto crypto,
        Func<RemotePeerConfiguration, PeerClientTimeoutProfile, Result<HttpClient, string>> clientForPeer,
        RemotePeerRegistry peers,
        TimeProvider clock) =>
        new(crypto, clientForPeer, peers, clock, useProfileSelector: true);

    private DirectMeshHttpsTransport(
        IPeerCrypto crypto,
        Func<RemotePeerConfiguration, PeerClientTimeoutProfile, Result<HttpClient, string>> clientForPeer,
        RemotePeerRegistry peers,
        TimeProvider clock,
        bool useProfileSelector)
    {
        _ = useProfileSelector;
        ArgumentNullException.ThrowIfNull(crypto);
        ArgumentNullException.ThrowIfNull(clientForPeer);
        ArgumentNullException.ThrowIfNull(peers);
        ArgumentNullException.ThrowIfNull(clock);
        _crypto = crypto;
        _clientForPeer = clientForPeer;
        _peers = peers;
        _clock = clock;
    }

    public PeerTransportKind Kind => PeerTransportKind.DirectMesh;

    internal TimeSpan? SyncTimeoutOverride { get; init; }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The HTTP client factory or caller owns the handler and disposes it when the client lifetime ends.")]
    internal static SocketsHttpHandler CreatePrimaryHandler(ReadOnlyMemory<byte> expectedSigningSpki)
    {
        byte[] pinnedSpki = expectedSigningSpki.ToArray();
        SocketsHttpHandler handler = OutboundPrimaryHandler.Create();
        handler.SslOptions.RemoteCertificateValidationCallback =
            (_, certificate, _, sslPolicyErrors) => ValidatePeerCertificate(certificate, sslPolicyErrors, pinnedSpki);
        return handler;
    }

    internal static bool ValidatePeerCertificate(
        X509Certificate? certificate,
        SslPolicyErrors sslPolicyErrors,
        ReadOnlySpan<byte> expectedSigningSpki)
    {
        _ = sslPolicyErrors;
        if (certificate is null || expectedSigningSpki.IsEmpty)
        {
            return false;
        }

        byte[] leafSpki = ExportLeafSpki(certificate);
        return leafSpki.Length > 0 && CryptographicOperations.FixedTimeEquals(leafSpki, expectedSigningSpki);
    }

    private static byte[] ExportLeafSpki(X509Certificate certificate)
    {
        if (certificate is X509Certificate2 cert2)
        {
            return cert2.PublicKey.ExportSubjectPublicKeyInfo();
        }

        using X509Certificate2 loaded = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        return loaded.PublicKey.ExportSubjectPublicKeyInfo();
    }

    private static Func<RemotePeerConfiguration, PeerClientTimeoutProfile, Result<HttpClient, string>> CreateFixedClientAccessor(HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return (_, _) => Result<HttpClient, string>.Success(client);
    }

    private static Func<RemotePeerConfiguration, PeerClientTimeoutProfile, Result<HttpClient, string>> WrapClientAccessor(Func<MachineId, HttpClient> accessor)
    {
        ArgumentNullException.ThrowIfNull(accessor);
        return (peer, _) => Result<HttpClient, string>.Success(accessor(peer.Machine));
    }

    internal static bool IsSyncOrProbePath(string pathAndQuery) =>
        pathAndQuery.StartsWith("/api/peer/v2/sync", StringComparison.Ordinal)
        || pathAndQuery.StartsWith("/api/peer/v2/telemetry", StringComparison.Ordinal)
        || pathAndQuery.StartsWith("/api/peer/v2/dashboard", StringComparison.Ordinal);

    internal static bool IsLongMutationPath(string pathAndQuery) =>
        pathAndQuery.StartsWith("/api/peer/v2/remote-switch", StringComparison.Ordinal)
        || pathAndQuery.StartsWith("/api/peer/v2/remote-release", StringComparison.Ordinal)
        || pathAndQuery.StartsWith("/api/peer/v2/assign", StringComparison.Ordinal)
        || pathAndQuery.StartsWith("/api/peer/v2/refresh", StringComparison.Ordinal)
        || pathAndQuery.StartsWith("/api/peer/v2/import", StringComparison.Ordinal)
        || (pathAndQuery.StartsWith("/api/peer/v2/accounts/", StringComparison.Ordinal)
            && (pathAndQuery.EndsWith("/assign", StringComparison.Ordinal)
                || pathAndQuery.EndsWith("/refresh", StringComparison.Ordinal)));

    internal static PeerClientTimeoutProfile TimeoutProfileFor(string pathAndQuery)
    {
        if (IsSyncOrProbePath(pathAndQuery))
        {
            return PeerClientTimeoutProfile.SyncProbe;
        }

        return IsLongMutationPath(pathAndQuery)
            ? PeerClientTimeoutProfile.LongMutation
            : PeerClientTimeoutProfile.Standard;
    }

    public async Task<Result<PeerTransportResponse, string>> SendAsync(
        PeerTransportRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        RemotePeerConfiguration? peer = _peers.ForMachine(request.Target.Machine);
        if (peer is null)
        {
            return Result<PeerTransportResponse, string>.Failure("no remote peer configured for " + request.Target.Machine.Value);
        }

        if (!TryParseOperation(request.Operation, out HttpMethod method, out string pathAndQuery))
        {
            return Result<PeerTransportResponse, string>.Failure("invalid peer transport operation: " + request.Operation);
        }

        if (!FleetConfigurationParser.IsRootOriginUri(peer.Endpoint.BaseUri))
        {
            return Result<PeerTransportResponse, string>.Failure("peer baseUrl must not include a path prefix, query, or fragment");
        }

        Uri requestUri = new(peer.Endpoint.BaseUri, pathAndQuery);
        string canonicalPathAndQuery = Uri.UnescapeDataString(requestUri.AbsolutePath) + requestUri.Query;
        long timestamp = _clock.GetUtcNow().ToUnixTimeSeconds();
        string nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        string bodyHash = SignedRequestCanonicalizer.HashBodySha256Hex(request.Payload.Span);
        Result<ReadOnlyMemory<byte>, string> canonical = SignedRequestCanonicalizer.Build(new CanonicalRequestInput
        {
            Method = method.Method,
            PathAndQuery = canonicalPathAndQuery,
            BodySha256Hex = bodyHash,
            TimestampUnixSeconds = timestamp,
            Nonce = nonce,
            TargetMachine = peer.Machine.Value,
        });
        if (canonical.IsFailure)
        {
            return Result<PeerTransportResponse, string>.Failure(canonical.Error);
        }

        Result<PeerSignature, string> signed = _crypto.Sign(canonical.Value);
        if (signed.IsFailure)
        {
            return Result<PeerTransportResponse, string>.Failure(signed.Error);
        }

        using HttpRequestMessage message = new(method, requestUri);
        message.Headers.Add(PeerAuthHeaders.PeerKey, signed.Value.KeyId);
        message.Headers.Add(PeerAuthHeaders.Timestamp, timestamp.ToString(CultureInfo.InvariantCulture));
        message.Headers.Add(PeerAuthHeaders.Nonce, nonce);
        message.Headers.Add(PeerAuthHeaders.Target, peer.Machine.Value);
        message.Headers.Add(PeerAuthHeaders.Signature, Convert.ToBase64String(signed.Value.Signature.Span));
        AppTelemetry.InjectTraceParent(message);
        if (request.Payload.Length > 0 || method == HttpMethod.Post)
        {
            message.Content = new ByteArrayContent(request.Payload.ToArray());
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        PeerClientTimeoutProfile timeoutProfile = TimeoutProfileFor(pathAndQuery);
        bool isSyncOrProbe = timeoutProfile == PeerClientTimeoutProfile.SyncProbe;
        TimeSpan syncTimeout = SyncTimeoutOverride ?? RemotePeerHttpClientPool.SyncProbeTimeout;
        using CancellationTokenSource? timeoutCts = isSyncOrProbe
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        timeoutCts?.CancelAfter(syncTimeout);
        CancellationToken effectiveToken = timeoutCts?.Token ?? cancellationToken;

        try
        {
            Result<HttpClient, string> clientResult = _clientForPeer(peer, timeoutProfile);
            if (clientResult.IsFailure)
            {
                return Result<PeerTransportResponse, string>.Failure(clientResult.Error);
            }

            using HttpResponseMessage response = await clientResult.Value.SendAsync(message, effectiveToken);
            byte[] responseBytes = await response.Content.ReadAsByteArrayAsync(effectiveToken);
            return Result<PeerTransportResponse, string>.Success(
                new PeerTransportResponse((int)response.StatusCode, responseBytes));
        }
        catch (OperationCanceledException) when (timeoutCts is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested)
        {
            return Result<PeerTransportResponse, string>.Failure(
                "peer transport timed out after " + syncTimeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + "s");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException or ObjectDisposedException)
        {
            return Result<PeerTransportResponse, string>.Failure("peer transport error: " + exception.Message);
        }
    }

    public async Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken)
    {
        Result<PeerTransportResponse, string> response = await SendAsync(
            new PeerTransportRequest(target, "GET /api/peer/v2/dashboard", ReadOnlyMemory<byte>.Empty, _clock.GetUtcNow()),
            cancellationToken);
        if (response.IsFailure)
        {
            return Result<Unit, string>.Failure(response.Error);
        }

        return response.Value.StatusCode is >= 200 and < 300
            ? Result<Unit, string>.Success(Unit.Value)
            : Result<Unit, string>.Failure("peer probe returned HTTP " + response.Value.StatusCode.ToString(CultureInfo.InvariantCulture));
    }

    private static bool TryParseOperation(string operation, out HttpMethod method, out string pathAndQuery)
    {
        method = HttpMethod.Get;
        pathAndQuery = string.Empty;
        if (string.IsNullOrWhiteSpace(operation))
        {
            return false;
        }

        int space = operation.IndexOf(' ', StringComparison.Ordinal);
        if (space <= 0 || space >= operation.Length - 1)
        {
            return false;
        }

        string verb = operation[..space].Trim();
        string path = operation[(space + 1)..].Trim();
        if (!path.StartsWith('/'))
        {
            return false;
        }

        method = new HttpMethod(verb.ToUpperInvariant());
        pathAndQuery = path;
        return true;
    }
}
