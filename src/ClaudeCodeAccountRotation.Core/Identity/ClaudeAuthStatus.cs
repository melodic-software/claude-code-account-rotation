namespace ClaudeCodeAccountRotation.Core.Identity;

public sealed record ClaudeAuthStatus(
    bool LoggedIn,
    string? Email,
    string? AuthMethod,
    string? OrganizationName,
    string? SubscriptionType,
    string? ProjectsDirectory);
