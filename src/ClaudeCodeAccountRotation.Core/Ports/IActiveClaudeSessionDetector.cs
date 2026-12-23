namespace ClaudeCodeAccountRotation.Core.Ports;

/// <summary>One active Claude Code CLI session or workflow detected on this machine.</summary>
public sealed record ActiveClaudeSession(int ProcessId, string ProcessName);

/// <summary>Result of probing this machine for active Claude Code sessions before a switch.</summary>
public sealed record ActiveClaudeSessionsSnapshot(
    IReadOnlyList<ActiveClaudeSession> Sessions,
    string? ProbeError = null)
{
    public static ActiveClaudeSessionsSnapshot Empty { get; } = new([]);

    public int Count => Sessions.Count;

    public bool HasActiveSessions => Sessions.Count > 0;
}

/// <summary>
/// Detects running Claude Code CLI sessions or workflows on the local host so
/// switching credentials does not abort in-flight sessions without explicit opt-in.
/// </summary>
public interface IActiveClaudeSessionDetector
{
    Task<ActiveClaudeSessionsSnapshot> DetectAsync(CancellationToken cancellationToken);
}
