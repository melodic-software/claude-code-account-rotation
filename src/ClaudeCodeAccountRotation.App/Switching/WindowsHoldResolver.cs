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
        MachineId? localMachine,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        LiveOwner? owner = liveOwner is null
            ? null
            : await liveOwner.ResolveAsync(liveFingerprint, liveAccount, cancellationToken);
        return await WithFamilyAsync(new WindowsHold(liveAccount?.Email, liveFingerprint), owner, profiles, localMachine, cancellationToken);
    }

    /// <summary><paramref name="live"/> with the family its recorded owner names, or else the one of the slot Windows holds.</summary>
    public static async Task<WindowsHold> WithFamilyAsync(
        WindowsHold live,
        LiveOwner? owner,
        ProfileFolderStore profiles,
        MachineId? localMachine,
        CancellationToken cancellationToken)
    {
        if (owner is { SessionFamily: SessionFamilyId recorded } && owner.Email == live.Account)
        {
            return live with { SessionFamily = recorded };
        }

        if (live.Account is AccountEmail account)
        {
            string accountFolder = profiles.FolderPathFor(account);
            if (Directory.Exists(accountFolder)
                && await SessionFamilyStore.FindHeldSlotForSideAsync(accountFolder, SideName.Windows, live.Fingerprint, localMachine, cancellationToken) is string heldSlot)
            {
                return live with { SessionFamily = SessionFamilyStore.FamilyIdFor(profiles.ProfilesRoot, heldSlot) };
            }
        }

        return live;
    }

    public static async Task<WindowsHold> ReadAsync(
        ClaudeStateFile stateFile,
        ICredentialPairStore pairs,
        ProfileFolderStore profiles,
        LiveOwnerRecord? liveOwner,
        MachineId? localMachine,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stateFile);
        ArgumentNullException.ThrowIfNull(pairs);
        OAuthAccountBlock? account = await stateFile.ReadAccountBlockAsync(cancellationToken);
        CredentialPair? pair = await pairs.TryReadLiveAsync(cancellationToken);
        return await ResolveAsync(account, pair?.Fingerprint, profiles, liveOwner, localMachine, cancellationToken);
    }
}
