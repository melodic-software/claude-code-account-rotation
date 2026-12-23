using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

internal sealed class InMemorySecretStore : ISecretStore
{
    private readonly Dictionary<(SecretKind Kind, string Email), string> _items = [];

    public string DisplayName { get; init; } = "the OS store";

    public Task<Result<Unit, string>> ProbeAsync(CancellationToken cancellationToken) =>
        Task.FromResult(Result<Unit, string>.Success(Unit.Value));

    public Task<Result<Unit, string>> WriteAsync(SecretKind kind, AccountEmail email, string value, CancellationToken cancellationToken)
    {
        _items[(kind, email.Value)] = value;
        return Task.FromResult(Result<Unit, string>.Success(Unit.Value));
    }

    public Task<Result<string?, string>> ReadAsync(SecretKind kind, AccountEmail email, CancellationToken cancellationToken) =>
        Task.FromResult(Result<string?, string>.Success(_items.GetValueOrDefault((kind, email.Value))));

    public Task<Result<Unit, string>> DeleteAsync(SecretKind kind, AccountEmail email, CancellationToken cancellationToken)
    {
        _items.Remove((kind, email.Value));
        return Task.FromResult(Result<Unit, string>.Success(Unit.Value));
    }
}
