using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.Core.Ports;

/// <summary>Underlying transport channel used to reach a peer target.</summary>
public enum PeerTransportKind
{
    LocalMailbox,
    DirectMesh,
    OutboundRelay,
}

/// <summary>One opaque request envelope sent to a peer target.</summary>
public sealed record PeerTransportRequest(
    TargetId Target,
    string Operation,
    ReadOnlyMemory<byte> Payload,
    DateTimeOffset SentAt);

/// <summary>One opaque response envelope returned by a peer target.</summary>
public sealed record PeerTransportResponse(
    int StatusCode,
    ReadOnlyMemory<byte> Payload);

/// <summary>
/// Transport-agnostic seam for sending peer protocol requests over local WSL
/// mailboxes, direct mesh links, or outbound relays without coupling Core logic
/// to HTTP or filesystem adapters.
/// </summary>
public interface IPeerTransport
{
    PeerTransportKind Kind { get; }

    Task<Result<PeerTransportResponse, string>> SendAsync(
        PeerTransportRequest request,
        CancellationToken cancellationToken);

    Task<Result<Unit, string>> ProbeAsync(
        TargetId target,
        CancellationToken cancellationToken);
}
