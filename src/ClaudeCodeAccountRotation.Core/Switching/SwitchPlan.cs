using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Switching;

public sealed record SwitchPlan(
    AccountEmail? Outgoing,
    string? OutgoingFolderPath,
    AccountEmail Incoming,
    string IncomingFolderPath,
    OAuthAccountBlock IncomingAccount);
