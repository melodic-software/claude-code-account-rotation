namespace ClaudeCodeAccountRotation.Core.Peers;

public static class FollowerUpgrade
{
    // EX_TEMPFAIL: https://man7.org/linux/man-pages/man3/sysexits.h.3head.html
    public const int ExitCode = 75;

    public const string LeaderVersionVariable = "CLAUDE_CODE_ACCOUNT_ROTATION_LEADER_VERSION";
}

public sealed class PeerExitedEventArgs(int exitCode, int generation) : EventArgs
{
    public int ExitCode { get; } = exitCode;

    public int Generation { get; } = generation;
}
