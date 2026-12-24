namespace ClaudeCodeAccountRotation.Core.Identity;

public sealed record LiveAccountState(
    string LiveConfigDirectory,
    string StateFilePath,
    OAuthAccountBlock? Account,
    bool HasCredentials,
    RefreshTokenFingerprint? Fingerprint,
    string? FreshLockFileName);
