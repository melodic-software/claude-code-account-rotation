using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.Core.Fleet;

public sealed record RemotePeerEndpoint(
    PeerTransportKind Transport,
    Uri BaseUri,
    string PinnedPublicKey);

public sealed record RemotePeerPolicy(
    PeerScope Scope,
    IReadOnlyList<SideName> Sides,
    TimeSpan CommitBudget,
    IReadOnlyList<SideName>? InboundSides = null)
{
    public static readonly TimeSpan DefaultCommitBudget = TimeSpan.FromSeconds(20);

    public bool IsOutboundSideAuthorized(SideName side, IEnumerable<string>? reportedSides)
    {
        if (Sides.Count > 0)
        {
            return Sides.Contains(side);
        }

        if (Scope is not (PeerScope.FullOperator or PeerScope.SingleSlotLeased))
        {
            return false;
        }

        return reportedSides is not null
            && reportedSides.Any(reported => string.Equals(reported, side.Value, StringComparison.Ordinal));
    }

    public bool IsInboundSideAuthorized(SideName targetSide) => (InboundSides ?? Sides).Contains(targetSide);
}

public sealed record RemotePeerConfiguration(
    MachineId Machine,
    string Label,
    RemotePeerEndpoint Endpoint,
    RemotePeerPolicy Policy,
    bool Paused = false);
