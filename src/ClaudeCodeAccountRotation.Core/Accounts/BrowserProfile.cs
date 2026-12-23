using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Accounts;

public sealed record BrowserProfile(
    BrowserFamily Browser,
    string Directory,
    string Name,
    AccountEmail? SignedInAs);
