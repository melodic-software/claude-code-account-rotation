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
    TimeSpan CommitBudget)
{
    public static readonly TimeSpan DefaultCommitBudget = TimeSpan.FromSeconds(20);
}

/// <summary>Configuration for one remote peer participating in the fleet.</summary>
public sealed record RemotePeerConfiguration(
    MachineId Machine,
    string Label,
    RemotePeerEndpoint Endpoint,
    RemotePeerPolicy Policy,
    bool Paused = false);
