using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Ports;

public enum SecretKind
{
    ConsoleApiKey,
    AdminKey,

    CiToken,
}

public interface ISecretStore
{
    string DisplayName => "the OS store";

    Task<Result<Unit, string>> ProbeAsync(CancellationToken cancellationToken);

    Task<Result<Unit, string>> WriteAsync(SecretKind kind, AccountEmail email, string value, CancellationToken cancellationToken);

    Task<Result<string?, string>> ReadAsync(SecretKind kind, AccountEmail email, CancellationToken cancellationToken);

    Task<Result<Unit, string>> DeleteAsync(SecretKind kind, AccountEmail email, CancellationToken cancellationToken);
}

public static class SecretNames
{
    public const string Product = "claude-code-account-rotation";

    public static string Kind(SecretKind kind) => kind switch
    {
        SecretKind.ConsoleApiKey => "console-api-key",
        SecretKind.AdminKey => "admin-key",
        SecretKind.CiToken => "ci-token",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public static string Target(SecretKind kind, AccountEmail email) => Product + ":" + Kind(kind) + ":" + email.Value;
}
