namespace ClaudeCodeAccountRotation.Core.Accounts;

public sealed record ListedApiKey(string Id, string Name, string Status, string? PartialKeyHint, DateTimeOffset? ExpiresAt);
