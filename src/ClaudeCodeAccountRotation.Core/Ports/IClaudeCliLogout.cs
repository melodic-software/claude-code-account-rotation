namespace ClaudeCodeAccountRotation.Core.Ports;

public interface IClaudeCliLogout
{
    Task<Result<Unit, string>> LogoutAsync(string configDirectory, CancellationToken cancellationToken);
}
