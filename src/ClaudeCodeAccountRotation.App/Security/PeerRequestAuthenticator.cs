using System.Globalization;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace ClaudeCodeAccountRotation.App.Security;

internal static class PeerAuthHeaders
{
    public const string PeerKey = "X-Ccar-Peer-Key";
    public const string Timestamp = "X-Ccar-Timestamp";
    public const string Nonce = "X-Ccar-Nonce";
    public const string Target = "X-Ccar-Peer-Target";
    public const string Signature = "X-Ccar-Signature";
    public const string ProtocolVersionHeader = "X-Ccar-Protocol-Version";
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

/// <summary>Thread-safe, hot-reloadable lookup table of configured remote peers by machine ID and pinned key ID.</summary>
internal sealed class RemotePeerRegistry
{
    private readonly Lock _lock = new();
    private Dictionary<MachineId, RemotePeerConfiguration> _byMachine = [];
    private Dictionary<string, RemotePeerConfiguration> _byKeyId = new(StringComparer.Ordinal);
    private Dictionary<MachineId, PeerPublicKeyBundle> _bundlesByMachine = [];
    private IReadOnlyList<RemotePeerConfiguration> _all = [];

    public RemotePeerRegistry(IReadOnlyList<RemotePeerConfiguration>? peers)
    {
        ReplaceAll(peers);
    }

    /// <summary>Raised whenever a peer is added, updated, removed, or the set is replaced.</summary>
    public event Action<MachineId?>? Changed;

    public IReadOnlyList<RemotePeerConfiguration> All
    {
        get
        {
            lock (_lock)
            {
                return _all;
            }
        }
    }

    public RemotePeerConfiguration? ForMachine(MachineId machine)
    {
        lock (_lock)
        {
            return _byMachine.TryGetValue(machine, out RemotePeerConfiguration? peer) ? peer : null;
        }
    }

    public RemotePeerConfiguration? ForKeyId(string keyId)
    {
        lock (_lock)
        {
            return _byKeyId.TryGetValue(keyId, out RemotePeerConfiguration? peer) ? peer : null;
        }
    }

    public bool TryGetBundle(MachineId machine, out PeerPublicKeyBundle? bundle)
    {
        lock (_lock)
        {
            return _bundlesByMachine.TryGetValue(machine, out bundle);
        }
    }

    public IReadOnlyDictionary<MachineId, PeerPublicKeyBundle> PinnedBundles()
    {
        lock (_lock)
        {
            return new Dictionary<MachineId, PeerPublicKeyBundle>(_bundlesByMachine);
        }
    }

    public void ReplaceAll(IReadOnlyList<RemotePeerConfiguration>? peers)
    {
        lock (_lock)
        {
            RebuildLocked(peers ?? []);
        }

        Changed?.Invoke(null);
    }

    public bool Upsert(RemotePeerConfiguration peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        Result<PeerPublicKeyBundle, string> parsed = PeerPublicKeyBundle.ParsePinned(peer.Endpoint.PinnedPublicKey);
        if (parsed.IsFailure)
        {
            return false;
        }

        lock (_lock)
        {
            List<RemotePeerConfiguration> updated = [.. _all.Where(existing => existing.Machine != peer.Machine), peer];
            RebuildLocked(updated);
        }

        Changed?.Invoke(peer.Machine);
        return true;
    }

    public bool Remove(MachineId machine)
    {
        lock (_lock)
        {
            if (!_byMachine.ContainsKey(machine))
            {
                return false;
            }

            List<RemotePeerConfiguration> updated = [.. _all.Where(existing => existing.Machine != machine)];
            RebuildLocked(updated);
        }

        Changed?.Invoke(machine);
        return true;
    }

    private void RebuildLocked(IReadOnlyList<RemotePeerConfiguration> peers)
    {
        Dictionary<MachineId, RemotePeerConfiguration> byMachine = [];
        Dictionary<string, RemotePeerConfiguration> byKeyId = new(StringComparer.Ordinal);
        Dictionary<MachineId, PeerPublicKeyBundle> bundles = [];
        List<RemotePeerConfiguration> valid = [];
        foreach (RemotePeerConfiguration peer in peers)
        {
            Result<PeerPublicKeyBundle, string> parsed = PeerPublicKeyBundle.ParsePinned(peer.Endpoint.PinnedPublicKey);
            if (parsed.IsFailure)
            {
                continue;
            }

            byMachine[peer.Machine] = peer;
            byKeyId[parsed.Value.KeyId] = peer;
            bundles[peer.Machine] = parsed.Value;
            valid.Add(peer);
        }

        _byMachine = byMachine;
        _byKeyId = byKeyId;
        _bundlesByMachine = bundles;
        _all = valid;
    }
}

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

        if (ValidateProtocolVersion(httpContext.Request) is (int statusCode, string error))
        {
            return Fail(statusCode, error);
        }

        DateTimeOffset now = _clock.GetUtcNow();
        var requestTime = DateTimeOffset.FromUnixTimeSeconds(headers.TimestampUnixSeconds);
        if (!SignedRequestCanonicalizer.IsWithinClockSkew(requestTime, now))
        {
            return Fail(StatusCodes.Status401Unauthorized, "peer request timestamp is outside allowed clock skew");
        }

        Result<byte[], (int StatusCode, string Error)> bodyRead = await ReadBodyBytesAsync(httpContext.Request, cancellationToken);
        if (bodyRead.IsFailure)
        {
            return Fail(bodyRead.Error.StatusCode, bodyRead.Error.Error);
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

        return IsPermitted(authenticated.Peer.Policy.Scope, requiredCapability)
            ? Result<AuthenticatedPeerContext, (int StatusCode, string Error)>.Success(authenticated)
            : Fail(StatusCodes.Status403Forbidden, "peer scope " + authenticated.Peer.Policy.Scope + " does not permit " + requiredCapability);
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

    private static (int StatusCode, string Error)? ValidateProtocolVersion(HttpRequest request)
    {
        if (!request.Headers.TryGetValue(PeerAuthHeaders.ProtocolVersionHeader, out StringValues rawValues)
            || rawValues.Count == 0)
        {
            return (
                StatusCodes.Status426UpgradeRequired,
                "missing " + PeerAuthHeaders.ProtocolVersionHeader + " header; expected " + ProtocolVersion.Current);
        }

        if (!TrySingleHeader(request, PeerAuthHeaders.ProtocolVersionHeader, out string versionText))
        {
            return (StatusCodes.Status400BadRequest, "malformed " + PeerAuthHeaders.ProtocolVersionHeader + " header");
        }

        if (!int.TryParse(versionText, NumberStyles.None, CultureInfo.InvariantCulture, out int rawVersion))
        {
            return (StatusCodes.Status400BadRequest, "invalid " + PeerAuthHeaders.ProtocolVersionHeader + " header");
        }

        Result<ProtocolVersion, string> parsed = ProtocolVersion.Parse(rawVersion);
        if (parsed.IsFailure)
        {
            return (StatusCodes.Status400BadRequest, parsed.Error);
        }

        if (!ProtocolVersion.Current.IsCompatibleWith(parsed.Value))
        {
            return (
                StatusCodes.Status426UpgradeRequired,
                "unsupported peer protocol version " + parsed.Value + "; expected " + ProtocolVersion.Current);
        }

        return null;
    }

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

    private static async Task<Result<byte[], (int StatusCode, string Error)>> ReadBodyBytesAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength > MaxBodyBytes)
        {
            return Result<byte[], (int StatusCode, string Error)>.Failure(
                (StatusCodes.Status413PayloadTooLarge, "peer request body exceeds maximum size"));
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
                    return Result<byte[], (int StatusCode, string Error)>.Failure(
                        (StatusCodes.Status413PayloadTooLarge, "peer request body exceeds maximum size"));
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            return Result<byte[], (int StatusCode, string Error)>.Failure(
                (StatusCodes.Status400BadRequest, "peer request body could not be read"));
        }

        request.Body.Position = 0;
        return Result<byte[], (int StatusCode, string Error)>.Success(buffer.ToArray());
    }

    private static Result<AuthenticatedPeerContext, (int StatusCode, string Error)> Fail(int statusCode, string error) =>
        Result<AuthenticatedPeerContext, (int StatusCode, string Error)>.Failure((statusCode, error));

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
