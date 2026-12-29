using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed class WindowsHoldResolver(ProfileFolderStore profiles, LiveOwnerRecord? liveOwner, MachineId? localMachine)
{
    public async Task<WindowsHold> ResolveAsync(
        OAuthAccountBlock? liveAccount,
        RefreshTokenFingerprint? liveFingerprint,
        CancellationToken cancellationToken)
    {
        LiveOwner? owner = liveOwner is null
            ? null
            : await liveOwner.ResolveAsync(liveFingerprint, liveAccount, cancellationToken);
        return await WithFamilyAsync(new WindowsHold(liveAccount?.Email, liveFingerprint), owner, cancellationToken);
    }

    public async Task<WindowsHold> WithFamilyAsync(WindowsHold live, LiveOwner? owner, CancellationToken cancellationToken)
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

    public async Task<WindowsHold> ReadAsync(ClaudeStateFile stateFile, ICredentialPairStore pairs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stateFile);
        ArgumentNullException.ThrowIfNull(pairs);
        OAuthAccountBlock? account = await stateFile.ReadAccountBlockAsync(cancellationToken);
        CredentialPair? pair = await pairs.TryReadLiveAsync(cancellationToken);
        return await ResolveAsync(account, pair?.Fingerprint, cancellationToken);
    }
}
