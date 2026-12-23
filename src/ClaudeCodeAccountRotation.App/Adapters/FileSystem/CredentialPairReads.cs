using System.Text.Json;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

/// <summary>Reads that answer null for a credential pair that cannot be read or parsed.</summary>
internal static class CredentialPairReads
{
    public static Task<CredentialPair?> TryReadLiveAsync(this ICredentialPairStore pairs, CancellationToken cancellationToken) =>
        OrNullAsync(() => pairs.ReadLiveAsync(cancellationToken));

    public static Task<CredentialPair?> TryReadParkedAsync(this ICredentialPairStore pairs, string slotPath, CancellationToken cancellationToken) =>
        OrNullAsync(() => pairs.ReadParkedAsync(slotPath, cancellationToken));

    private static async Task<CredentialPair?> OrNullAsync(Func<Task<CredentialPair?>> read)
    {
        try
        {
            return await read();
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
