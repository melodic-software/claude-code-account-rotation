using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

internal sealed class InMemorySecretStore : ISecretStore
{
    public Dictionary<(SecretKind Kind, string Email), string> Items { get; } = [];

    public string? ProbeError { get; set; }

    public string? DeleteError { get; set; }

    public Func<Task>? DuringWrite { get; set; }

    public Func<Task>? DuringDelete { get; set; }

    public int Reads { get; private set; }

    public int Writes { get; private set; }

    public string DisplayName { get; init; } = "the OS store";

    public Task<Result<Unit, string>> ProbeAsync(CancellationToken cancellationToken) =>
        Task.FromResult(ProbeError is string error ? Result<Unit, string>.Failure(error) : Result<Unit, string>.Success(Unit.Value));

    public async Task<Result<Unit, string>> WriteAsync(SecretKind kind, AccountEmail email, string value, CancellationToken cancellationToken)
    {
        Writes++;
        Items[(kind, email.Value)] = value;
        if (DuringWrite is not null)
        {
            await DuringWrite();
        }

        return Result<Unit, string>.Success(Unit.Value);
    }

    public Task<Result<string?, string>> ReadAsync(SecretKind kind, AccountEmail email, CancellationToken cancellationToken)
    {
        Reads++;
        return Task.FromResult(Result<string?, string>.Success(Items.GetValueOrDefault((kind, email.Value))));
    }

    public async Task<Result<Unit, string>> DeleteAsync(SecretKind kind, AccountEmail email, CancellationToken cancellationToken)
    {
        if (DeleteError is string error)
        {
            return Result<Unit, string>.Failure(error);
        }

        Items.Remove((kind, email.Value));
        if (DuringDelete is not null)
        {
            await DuringDelete();
        }

        return Result<Unit, string>.Success(Unit.Value);
    }
}
