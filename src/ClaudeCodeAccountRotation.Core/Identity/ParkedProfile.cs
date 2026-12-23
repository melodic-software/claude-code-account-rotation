namespace ClaudeCodeAccountRotation.Core.Identity;

public sealed record ParkedProfile(
    AccountEmail Email,
    string FolderPath,
    bool HasCredentials,
    OAuthAccountBlock? Account);
