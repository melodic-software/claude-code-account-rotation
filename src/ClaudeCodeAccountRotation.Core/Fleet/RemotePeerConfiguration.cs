using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.Core.Fleet;

/// <summary>Network endpoint and pinned peer public key for a remote machine.</summary>
public sealed record RemotePeerEndpoint(
    PeerTransportKind Transport,
    Uri BaseUri,
    string PinnedPublicKey);

/// <summary>Authorization scope, reachable sides, and commit timeout for a remote peer.</summary>
public sealed record RemotePeerPolicy(
    PeerScope Scope,
    IReadOnlyList<SideName> Sides,
    TimeSpan CommitBudget,
    IReadOnlyList<SideName>? InboundSides = null)
{
    public static readonly TimeSpan DefaultCommitBudget = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Whether this machine may target <paramref name="side"/> on the remote peer.
    /// Non-empty <see cref="Sides"/> restrict outbound targeting; an empty list
    /// falls back dynamically to live telemetry-reported sides for writable scopes.
    /// </summary>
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

    /// <summary>
    /// Whether the remote peer is authorized to act on <paramref name="targetSide"/>
    /// hosted by this machine. Explicit <see cref="InboundSides"/> take precedence;
    /// otherwise legacy non-empty <see cref="Sides"/> are enforced, and an empty
    /// <see cref="Sides"/> list authorizes all local sides hosted on this machine.
    /// </summary>
    public bool IsInboundSideAuthorized(SideName targetSide, Func<SideName, bool> isHostedLocally)
    {
        ArgumentNullException.ThrowIfNull(isHostedLocally);
        if (InboundSides is not null)
        {
            return InboundSides.Contains(targetSide);
        }

        return Sides.Count > 0
            ? Sides.Contains(targetSide)
            : isHostedLocally(targetSide);
    }
}

/// <summary>Configuration for one remote peer participating in the fleet.</summary>
public sealed record RemotePeerConfiguration(
    MachineId Machine,
    string Label,
    RemotePeerEndpoint Endpoint,
    RemotePeerPolicy Policy,
    bool Paused = false);
