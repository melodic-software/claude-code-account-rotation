using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

internal sealed record LoginCommands(LoginChildFactory Start, IClaudeCliAuthStatus AuthStatus, IClaudeCliLogout Logout, SubscriptionTierPolicy? TierPolicy = null);

internal sealed record LoginFolders(
    ProfileFolderStore Profiles,
    ClaudeStateFile StateFile,
    ICredentialPairStore? Pairs = null,
    SessionFamilyStore? SessionFamilies = null);
