using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.Core.Switching;

public sealed record SwitchOutcome(
    AccountEmail Now,
    AccountEmail? ParkedAs,
    Result<ClaudeAuthStatus, string> CliVerification,
    bool IdentityMismatchWarning,
    DateTimeOffset At);
