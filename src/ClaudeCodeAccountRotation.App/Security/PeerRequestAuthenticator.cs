using System.Globalization;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace ClaudeCodeAccountRotation.App.Security;

/// <summary>HTTP header names used by signed peer-v2 requests.</summary>
internal static class PeerAuthHeaders
{
    public const string PeerKey = "X-Ccar-Peer-Key";
    public const string Timestamp = "X-Ccar-Timestamp";
    public const string Nonce = "X-Ccar-Nonce";
    public const string Target = "X-Ccar-Peer-Target";
    public const string Signature = "X-Ccar-Signature";
}

/// <summary>Capability checked against <see cref="PeerScopePolicy"/> on a peer-v2 route.</summary>
internal enum PeerCapability
{
    ReportTelemetry,
    ExchangeSingleSlot,
    SyncRead,
    SyncWrite,
    PullParkedFamily,
    ReadRoster,
    ControlPlane,
    CiSecrets,
}

/// <summary>Authenticated remote peer identity and scope attached to <see cref="HttpContext.Items"/>.</summary>
internal sealed record AuthenticatedPeerContext(RemotePeerConfiguration Peer, string KeyId);

/// <summary>Lookup table of configured remote peers by machine ID and pinned key ID.</summary>
internal sealed class RemotePeerRegistry
{
    private readonly Dictionary<MachineId, RemotePeerConfiguration> _byMachine;
    private readonly Dictionary<string, RemotePeerConfiguration> _byKeyId;

    public RemotePeerRegistry(IReadOnlyList<RemotePeerConfiguration>? peers)
    {
        _byMachine = [];
        _byKeyId = new Dictionary<string, RemotePeerConfiguration>(StringComparer.Ordinal);
        List<RemotePeerConfiguration> valid = [];
        foreach (RemotePeerConfiguration peer in peers ?? [])
        {
            Result<PeerPublicKeyBundle, string> parsed = PeerPublicKeyBundle.ParsePinned(peer.Endpoint.PinnedPublicKey);
            if (parsed.IsFailure)
            {
                continue;
            }

            _byMachine[peer.Machine] = peer;
            _byKeyId[parsed.Value.KeyId] = peer;
            valid.Add(peer);
        }

        All = valid;
    }

    public IReadOnlyList<RemotePeerConfiguration> All { get; }

    public RemotePeerConfiguration? ForMachine(MachineId machine) =>
        _byMachine.TryGetValue(machine, out RemotePeerConfiguration? peer) ? peer : null;

    public RemotePeerConfiguration? ForKeyId(string keyId) =>
        _byKeyId.TryGetValue(keyId, out RemotePeerConfiguration? peer) ? peer : null;

    public IReadOnlyDictionary<MachineId, PeerPublicKeyBundle> PinnedBundles()
    {
        Dictionary<MachineId, PeerPublicKeyBundle> bundles = [];
        foreach (RemotePeerConfiguration peer in All)
        {
            Result<PeerPublicKeyBundle, string> parsed = PeerPublicKeyBundle.ParsePinned(peer.Endpoint.PinnedPublicKey);
            if (parsed.IsSuccess)
            {
                bundles[peer.Machine] = parsed.Value;
            }
        }

        return bundles;
    }
}

/// <summary>
/// Authenticates incoming <c>/api/peer/v2/*</c> requests using P-256 signatures,
/// canonical request bytes, clock-skew bounds, and replay-nonce rejection, then
/// enforces <see cref="PeerScopePolicy"/> fail-closed.
/// </summary>
internal sealed class PeerRequestAuthenticator
{
    public const int MaxBodyBytes = 256 * 1024;
    internal const int BufferHeadroomBytes = 4096;
    private static readonly TimeSpan _replayTtl = SignedRequestCanonicalizer.MaxSkew + SignedRequestCanonicalizer.MaxSkew;

    private readonly IPeerCrypto _crypto;
    private readonly PeerNonceReplayCache _replayCache;
    private readonly RemotePeerRegistry _peers;
    private readonly TimeProvider _clock;
    private readonly MachineId _localMachine;

    public PeerRequestAuthenticator(
        IPeerCrypto crypto,
        PeerNonceReplayCache replayCache,
        RemotePeerRegistry peers,
        TimeProvider clock,
        ClaudeCodeAccountRotationConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(crypto);
        ArgumentNullException.ThrowIfNull(replayCache);
        ArgumentNullException.ThrowIfNull(peers);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(configuration);
        _crypto = crypto;
        _replayCache = replayCache;
        _peers = peers;
        _clock = clock;
        _localMachine = (configuration.Machine ?? MachineConfiguration.Default).Id;
    }

    public async Task<Result<AuthenticatedPeerContext, (int StatusCode, string Error)>> AuthenticateIdentityAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        if (!TryReadHeaders(httpContext.Request, out RequestSignatureHeaders headers))
        {
            return Fail(StatusCodes.Status401Unauthorized, "missing or malformed peer authentication headers");
        }

        if (headers.TargetMachine != _localMachine)
        {
            return Fail(StatusCodes.Status401Unauthorized, "peer request target machine does not match this host");
        }

        RemotePeerConfiguration? peer = _peers.ForKeyId(headers.KeyId);
        if (peer is null)
        {
            return Fail(StatusCodes.Status401Unauthorized, "unknown peer key");
        }

        DateTimeOffset now = _clock.GetUtcNow();
        var requestTime = DateTimeOffset.FromUnixTimeSeconds(headers.TimestampUnixSeconds);
        if (!SignedRequestCanonicalizer.IsWithinClockSkew(requestTime, now))
        {
            return Fail(StatusCodes.Status401Unauthorized, "peer request timestamp is outside allowed clock skew");
        }

        Result<byte[], BodyReadFailure> bodyRead = await ReadBodyBytesAsync(httpContext.Request, cancellationToken);
        if (bodyRead.IsFailure)
        {
            int status = bodyRead.Error.Kind == BodyReadErrorKind.PayloadTooLarge
                ? StatusCodes.Status413PayloadTooLarge
                : StatusCodes.Status400BadRequest;
            return Fail(status, bodyRead.Error.Message);
        }

        string pathAndQuery = httpContext.Request.Path.Value + httpContext.Request.QueryString.Value;
        string bodyHash = SignedRequestCanonicalizer.HashBodySha256Hex(bodyRead.Value);
        Result<ReadOnlyMemory<byte>, string> canonical = SignedRequestCanonicalizer.Build(new CanonicalRequestInput
        {
            Method = httpContext.Request.Method,
            PathAndQuery = pathAndQuery,
            BodySha256Hex = bodyHash,
            TimestampUnixSeconds = headers.TimestampUnixSeconds,
            Nonce = headers.Nonce,
            TargetMachine = headers.TargetMachine.Value,
        });
        if (canonical.IsFailure)
        {
            return Fail(StatusCodes.Status401Unauthorized, canonical.Error);
        }

        Result<bool, string> verified = _crypto.Verify(
            canonical.Value,
            new PeerSignature(headers.KeyId, headers.SignatureBytes),
            peer.Machine);
        if (verified.IsFailure || !verified.Value)
        {
            return Fail(StatusCodes.Status401Unauthorized, "invalid peer request signature");
        }

        if (!_replayCache.TryRecord(headers.KeyId, headers.Nonce, now, _replayTtl))
        {
            return Fail(StatusCodes.Status401Unauthorized, "replayed or rejected peer request nonce");
        }

        AuthenticatedPeerContext authenticated = new(peer, headers.KeyId);
        httpContext.Items[typeof(AuthenticatedPeerContext)] = authenticated;
        return Result<AuthenticatedPeerContext, (int StatusCode, string Error)>.Success(authenticated);
    }

    public async Task<Result<AuthenticatedPeerContext, (int StatusCode, string Error)>> AuthenticateAsync(
        HttpContext httpContext,
        PeerCapability requiredCapability,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        AuthenticatedPeerContext authenticated;
        if (httpContext.Items.TryGetValue(typeof(AuthenticatedPeerContext), out object? existing)
            && existing is AuthenticatedPeerContext preAuthenticated)
        {
            authenticated = preAuthenticated;
        }
        else
        {
            Result<AuthenticatedPeerContext, (int StatusCode, string Error)> identity =
                await AuthenticateIdentityAsync(httpContext, cancellationToken);
            if (identity.IsFailure)
            {
                return identity;
            }

            authenticated = identity.Value;
        }

        return !IsPermitted(authenticated.Peer.Policy.Scope, requiredCapability)
            ? Fail(StatusCodes.Status403Forbidden, "peer scope " + authenticated.Peer.Policy.Scope + " does not permit " + requiredCapability)
            : Result<AuthenticatedPeerContext, (int StatusCode, string Error)>.Success(authenticated);
    }

    public static bool IsPermitted(PeerScope scope, PeerCapability capability) => capability switch
    {
        PeerCapability.ReportTelemetry => PeerScopePolicy.CanReportTelemetry(scope),
        PeerCapability.ExchangeSingleSlot => PeerScopePolicy.CanExchangeSingleSlot(scope),
        PeerCapability.SyncRead => PeerScopePolicy.CanSyncRead(scope),
        PeerCapability.SyncWrite => PeerScopePolicy.CanSyncWrite(scope),
        PeerCapability.PullParkedFamily => PeerScopePolicy.CanPullParkedFamily(scope),
        PeerCapability.ReadRoster => PeerScopePolicy.CanReadRoster(scope),
        PeerCapability.ControlPlane => PeerScopePolicy.CanMutateControlPlane(scope),
        PeerCapability.CiSecrets => PeerScopePolicy.CanAccessCiSecrets(scope),
        _ => false,
    };

    private static bool TryReadHeaders(HttpRequest request, out RequestSignatureHeaders parsed)
    {
        parsed = default;
        if (!TrySingleHeader(request, PeerAuthHeaders.PeerKey, out string keyId)
            || !TrySingleHeader(request, PeerAuthHeaders.Timestamp, out string timestampText)
            || !TrySingleHeader(request, PeerAuthHeaders.Nonce, out string nonce)
            || !TrySingleHeader(request, PeerAuthHeaders.Signature, out string signatureText))
        {
            return false;
        }

        if (!TrySingleHeader(request, PeerAuthHeaders.Target, out string targetText))
        {
            return false;
        }

        Result<MachineId, string> targetMachine = MachineId.Parse(targetText);
        if (targetMachine.IsFailure)
        {
            return false;
        }

        if (!long.TryParse(timestampText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long timestamp)
            || timestamp < 0
            || timestamp > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            return false;
        }

        byte[] signatureBytes;
        try
        {
            signatureBytes = Convert.FromBase64String(signatureText);
        }
        catch (FormatException)
        {
            return false;
        }

        if (signatureBytes.Length == 0)
        {
            return false;
        }

        parsed = new RequestSignatureHeaders(keyId, timestamp, nonce, signatureBytes, targetMachine.Value);
        return true;
    }

    private static bool TrySingleHeader(HttpRequest request, string name, out string value)
    {
        value = string.Empty;
        if (!request.Headers.TryGetValue(name, out StringValues values) || values.Count != 1)
        {
            return false;
        }

        string candidate = values[0] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        value = candidate.Trim();
        return true;
    }

    private static async Task<Result<byte[], BodyReadFailure>> ReadBodyBytesAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength > MaxBodyBytes)
        {
            return Result<byte[], BodyReadFailure>.Failure(
                new BodyReadFailure(BodyReadErrorKind.PayloadTooLarge, "peer request body exceeds maximum size"));
        }

        request.EnableBuffering(bufferThreshold: MaxBodyBytes, bufferLimit: MaxBodyBytes + BufferHeadroomBytes);
        request.Body.Position = 0;
        using MemoryStream buffer = new();
        byte[] chunk = new byte[BufferHeadroomBytes];
        int total = 0;
        try
        {
            while (true)
            {
                int read = await request.Body.ReadAsync(chunk, cancellationToken);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > MaxBodyBytes)
                {
                    return Result<byte[], BodyReadFailure>.Failure(
                        new BodyReadFailure(BodyReadErrorKind.PayloadTooLarge, "peer request body exceeds maximum size"));
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            return Result<byte[], BodyReadFailure>.Failure(
                new BodyReadFailure(BodyReadErrorKind.UnreadableBody, "peer request body could not be read"));
        }

        request.Body.Position = 0;
        return Result<byte[], BodyReadFailure>.Success(buffer.ToArray());
    }

    private static Result<AuthenticatedPeerContext, (int StatusCode, string Error)> Fail(int statusCode, string error) =>
        Result<AuthenticatedPeerContext, (int StatusCode, string Error)>.Failure((statusCode, error));

    private enum BodyReadErrorKind
    {
        PayloadTooLarge,
        UnreadableBody,
    }

    private readonly record struct BodyReadFailure(BodyReadErrorKind Kind, string Message);

    private readonly record struct RequestSignatureHeaders(
        string KeyId,
        long TimestampUnixSeconds,
        string Nonce,
        byte[] SignatureBytes,
        MachineId TargetMachine);
}

/// <summary>Endpoint filter applying <see cref="PeerRequestAuthenticator"/> with a fixed capability requirement.</summary>
internal sealed class PeerCapabilityFilter(
    PeerRequestAuthenticator authenticator,
    PeerCapability capability) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        Result<AuthenticatedPeerContext, (int StatusCode, string Error)> result =
            await authenticator.AuthenticateAsync(context.HttpContext, capability, context.HttpContext.RequestAborted);
        if (result.IsFailure)
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { error = result.Error.Error }, statusCode: result.Error.StatusCode);
        }

        return await next(context);
    }
}
