using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.Core.Ports;

public enum PeerTransportKind
{
    LocalMailbox,
    DirectMesh,
    OutboundRelay,
}

public sealed record PeerTransportRequest(
    TargetId Target,
    string Operation,
    ReadOnlyMemory<byte> Payload,
    DateTimeOffset SentAt);

public sealed record PeerTransportResponse(
    int StatusCode,
    ReadOnlyMemory<byte> Payload);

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
