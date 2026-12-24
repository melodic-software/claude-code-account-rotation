namespace ClaudeCodeAccountRotation.Core.Fleet;

public sealed record PeerDrainPrepareResult(bool Ready, string? Token, string Detail);

public sealed record PeerDrainCommitResult(bool Stopped, string Detail);
