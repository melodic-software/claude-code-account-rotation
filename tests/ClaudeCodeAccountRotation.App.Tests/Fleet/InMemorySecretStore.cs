using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

internal sealed class InMemorySecretStore : ISecretStore
{
    public Dictionary<(SecretKind Kind, string Email), string> Items { get; } = [];

    public string? DeleteError { get; set; }

    public int Reads { get; private set; }

    public string DisplayName { get; init; } = "the OS store";

    public Task<Result<Unit, string>> ProbeAsync(CancellationToken cancellationToken) =>
        Task.FromResult(Result<Unit, string>.Success(Unit.Value));

    public Task<Result<Unit, string>> WriteAsync(SecretKind kind, AccountEmail email, string value, CancellationToken cancellationToken)
    {
        Items[(kind, email.Value)] = value;
        return Task.FromResult(Result<Unit, string>.Success(Unit.Value));
    }

    public Task<Result<string?, string>> ReadAsync(SecretKind kind, AccountEmail email, CancellationToken cancellationToken)
    {
        Reads++;
        return Task.FromResult(Result<string?, string>.Success(Items.GetValueOrDefault((kind, email.Value))));
    }

    public Task<Result<Unit, string>> DeleteAsync(SecretKind kind, AccountEmail email, CancellationToken cancellationToken)
    {
        if (DeleteError is string error)
        {
            return Task.FromResult(Result<Unit, string>.Failure(error));
        }

        Items.Remove((kind, email.Value));
        return Task.FromResult(Result<Unit, string>.Success(Unit.Value));
    }
}
