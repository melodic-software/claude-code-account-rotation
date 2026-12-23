using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Accounts;

/// <summary>
/// Ties each <see cref="SecretKind"/> to the day the roster records it was
/// stored, so a store is asked only for a secret the roster says it holds.
/// </summary>
internal static class StoredSecretReads
{
    public static DateOnly? StoredOn(this RosterEntry entry, SecretKind kind) => kind switch
    {
        SecretKind.AdminKey => entry.AdminKeySetOn,
        SecretKind.CiToken => entry.CiTokenStoredOn,
        _ => entry.ConsoleApiKeySetOn,
    };

    /// <summary>The stored secret, or null with no store read when the roster records none.</summary>
    public static Task<Result<string?, string>> ReadRecordedAsync(this ISecretStore store, RosterEntry entry, SecretKind kind, CancellationToken cancellationToken) =>
        entry.StoredOn(kind) is null
            ? Task.FromResult(Result<string?, string>.Success(null))
            : store.ReadAsync(kind, entry.Email, cancellationToken);
}
