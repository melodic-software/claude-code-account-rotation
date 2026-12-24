namespace ClaudeCodeAccountRotation.Core.Ports;

public sealed record ClaudeAuthStatus(
    bool LoggedIn,
    string? Email,
    string? AuthMethod,
    string? OrganizationName,
    string? SubscriptionType,
    string? ProjectsDirectory);

public interface IClaudeCliAuthStatus
{
    Task<Result<ClaudeAuthStatus, string>> ReadAsync(string? configDirectory, CancellationToken cancellationToken);
}
