namespace ClaudeCodeAccountRotation.Core.Fleet;

/// <summary>
/// Phase 1 response of a two-phase peer drain: confirms no switch, import, or
/// role assignment is in flight and reserves a short-lived drain token.
/// </summary>
public sealed record PeerDrainPrepareResult(bool Ready, string? Token, string Detail);

/// <summary>
/// Phase 2 response of a two-phase peer drain: confirms the peer accepted the
/// prepared token and initiated graceful shutdown.
/// </summary>
public sealed record PeerDrainCommitResult(bool Stopped, string Detail);
