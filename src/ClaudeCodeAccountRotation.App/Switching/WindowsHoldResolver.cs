using System.Text.Json;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Switching;

/// <summary>
/// Resolves what the Windows live directory holds — account, fingerprint, and
/// session family — falling back to <see cref="SessionFamilyStore.FindHeldSlotForSideAsync"/>
/// whenever <c>live-owner.json</c> is absent or stale.
/// </summary>
internal static class WindowsHoldResolver
{
    public static async Task<WindowsHold> ResolveAsync(
        OAuthAccountBlock? liveAccount,
        RefreshTokenFingerprint? liveFingerprint,
        ProfileFolderStore profiles,
        LiveOwnerRecord? liveOwner,
        CancellationToken cancellationToken,
        MachineId? localMachine = null)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        LiveOwner? owner = liveOwner is null
            ? null
            : await liveOwner.ResolveAsync(liveFingerprint, liveAccount, cancellationToken);
        SessionFamilyId? family = owner is not null && owner.Email == liveAccount?.Email
            ? owner.SessionFamily
            : null;
        if (family is null && liveAccount?.Email is AccountEmail liveEmail)
        {
            string accountFolder = profiles.FolderPathFor(liveEmail);
            if (Directory.Exists(accountFolder)
                && await SessionFamilyStore.FindHeldSlotForSideAsync(accountFolder, SideName.Windows, liveFingerprint, cancellationToken, localMachine) is string heldSlot)
            {
                family = SessionFamilyStore.FamilyIdFor(profiles.ProfilesRoot, heldSlot);
            }
        }

        return new WindowsHold(liveAccount?.Email, liveFingerprint, family);
    }

    public static async Task<WindowsHold> ReadAsync(
        ClaudeStateFile stateFile,
        ICredentialPairStore pairs,
        ProfileFolderStore profiles,
        LiveOwnerRecord? liveOwner,
        CancellationToken cancellationToken,
        MachineId? localMachine = null)
    {
        ArgumentNullException.ThrowIfNull(stateFile);
        ArgumentNullException.ThrowIfNull(pairs);
        OAuthAccountBlock? account = await stateFile.ReadAccountBlockAsync(cancellationToken);
        CredentialPair? pair = null;
        try
        {
            pair = await pairs.ReadLiveAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            _ = exception;
        }

        return await ResolveAsync(account, pair?.Fingerprint, profiles, liveOwner, cancellationToken, localMachine);
    }
}
