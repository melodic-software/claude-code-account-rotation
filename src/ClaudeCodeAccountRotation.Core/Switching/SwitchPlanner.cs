using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Switching;

/// <summary>
/// Decides whether a switch may proceed and what it moves. Pure: every guard
/// from the swap spike, in the spike's order, then the three the plan review
/// added, with the two the shared store needs among the target's guards.
/// Nothing here touches the machine.
/// </summary>
public static class SwitchPlanner
{
    public static Result<SwitchPlan, SwitchRefusal> Plan(SwitchPlanningInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        AccountEmail? liveEmail = input.Live.Account?.Email;
        bool ownerMismatch = input.LiveFingerprintOwner is AccountEmail owner && liveEmail is AccountEmail named && owner != named;
        if (input.JournalOpen || ownerMismatch)
        {
            return Refuse(SwitchRefusal.LiveIdentityUnverified);
        }

        if (input.Live.HasCredentials && liveEmail is null)
        {
            return Refuse(SwitchRefusal.LiveIdentityUnverified);
        }

        if (SameDirectory(input.Target.FolderPath, input.Live.LiveConfigDirectory))
        {
            return Refuse(SwitchRefusal.TargetIsLiveDirectory);
        }

        if (liveEmail is not null && input.Target.Account?.Email == liveEmail)
        {
            return Refuse(SwitchRefusal.AlreadyOnTarget);
        }

        if (input.TargetSlot is SlotState.HeldElsewhere)
        {
            return Refuse(SwitchRefusal.HeldByOtherSide);
        }

        if (input.TargetSlot is SlotState.InTransit)
        {
            return Refuse(SwitchRefusal.SlotInTransit);
        }

        if (input.OutgoingSlotInTransit && input.Live.HasCredentials)
        {
            return Refuse(SwitchRefusal.SlotInTransit);
        }

        if (input.OutgoingSlotHoldsPair && input.Live.HasCredentials)
        {
            return Refuse(SwitchRefusal.OutgoingSlotHoldsPair);
        }

        if (!input.Target.HasCredentials || input.TargetCredentials is null)
        {
            return Refuse(SwitchRefusal.TargetHasNoCredentials);
        }

        if (input.Target.Account?.Email is not AccountEmail incoming)
        {
            return Refuse(SwitchRefusal.TargetHasNoAccountBlock);
        }

        if (input.LiveCredentials is not null && input.LiveCredentials.Fingerprint == input.TargetCredentials.Fingerprint)
        {
            return Refuse(SwitchRefusal.SharesLiveRefreshToken);
        }

        if (input.Live.FreshLockFileName is not null)
        {
            return Refuse(SwitchRefusal.RefreshLockPresent);
        }

        if (input.TargetHasRecoveryFile)
        {
            return Refuse(SwitchRefusal.TargetStrandedInRecovery);
        }

        if (input.TargetLoginDead
            || (input.TargetCredentials.LoginExpiresAt is DateTimeOffset loginExpiresAt && loginExpiresAt <= input.Now))
        {
            return Refuse(SwitchRefusal.TargetLoginExpired);
        }

        if (input.Policy.Unreadable)
        {
            return Refuse(SwitchRefusal.ManagedPolicyUnreadable);
        }

        if (input.Policy.BlocksSwitching)
        {
            return Refuse(SwitchRefusal.SwitchingBlockedByManagedPolicy);
        }

        AccountEmail? outgoing = input.Live.HasCredentials ? liveEmail : null;
        string? outgoingFolderPath = outgoing is AccountEmail parkedAs
            ? input.OutgoingFolderPathOverride ?? Path.Combine(input.ProfilesRoot, ProfileFolderName.FromEmail(parkedAs))
            : null;

        return Result<SwitchPlan, SwitchRefusal>.Success(new SwitchPlan(
            outgoing,
            outgoingFolderPath,
            incoming,
            input.Target.FolderPath,
            input.Target.Account));
    }

    private static bool SameDirectory(string first, string second)
    {
        string left = Path.TrimEndingDirectorySeparator(Path.GetFullPath(first));
        string right = Path.TrimEndingDirectorySeparator(Path.GetFullPath(second));
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(left, right, comparison);
    }

    private static Result<SwitchPlan, SwitchRefusal> Refuse(SwitchRefusal refusal) =>
        Result<SwitchPlan, SwitchRefusal>.Failure(refusal);
}
