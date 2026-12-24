using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Switching;

public static class SwitchPlanner
{
    public static Result<SwitchPlan, SwitchRefusal> Plan(SwitchPlanningInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        AccountEmail? liveEmail = input.Live.Account?.Email;
        SwitchRefusal? unavailable = LiveSideRefusal(input, liveEmail) ?? SlotRefusal(input);
        if (unavailable is SwitchRefusal refusal)
        {
            return Refuse(refusal);
        }

        if (!input.Target.HasCredentials || input.TargetCredentials is null)
        {
            return Refuse(SwitchRefusal.TargetHasNoCredentials);
        }

        if (input.Target.Account?.Email is not AccountEmail incoming)
        {
            return Refuse(SwitchRefusal.TargetHasNoAccountBlock);
        }

        SwitchRefusal? unusable = TargetCredentialsRefusal(input, input.TargetCredentials) ?? input.Policy.RefusalOrNull();
        if (unusable is SwitchRefusal credentialsRefusal)
        {
            return Refuse(credentialsRefusal);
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

    public static bool SameDirectory(string first, string second)
    {
        string left = Path.TrimEndingDirectorySeparator(Path.GetFullPath(first));
        string right = Path.TrimEndingDirectorySeparator(Path.GetFullPath(second));
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(left, right, comparison);
    }

    private static SwitchRefusal? LiveSideRefusal(SwitchPlanningInput input, AccountEmail? liveEmail)
    {
        bool ownerMismatch = input.LiveFingerprintOwner is AccountEmail owner && liveEmail is AccountEmail named && owner != named;
        if (input.JournalOpen || ownerMismatch)
        {
            return SwitchRefusal.LiveIdentityUnverified;
        }

        if (input.Live.HasCredentials && liveEmail is null)
        {
            return SwitchRefusal.LiveIdentityUnverified;
        }

        if (SameDirectory(input.Target.FolderPath, input.Live.LiveConfigDirectory))
        {
            return SwitchRefusal.TargetIsLiveDirectory;
        }

        return liveEmail is not null && input.Target.Account?.Email == liveEmail
            ? SwitchRefusal.AlreadyOnTarget
            : null;
    }

    private static SwitchRefusal? SlotRefusal(SwitchPlanningInput input) => input switch
    {
        { TargetSlot: SlotState.HeldElsewhere } => SwitchRefusal.HeldByOtherSide,
        { TargetSlot: SlotState.InTransit } => SwitchRefusal.SlotInTransit,
        { OutgoingSlotInTransit: true, Live.HasCredentials: true } => SwitchRefusal.SlotInTransit,
        { OutgoingSlotHoldsPair: true, Live.HasCredentials: true } => SwitchRefusal.OutgoingSlotHoldsPair,
        _ => null,
    };

    private static SwitchRefusal? TargetCredentialsRefusal(SwitchPlanningInput input, CredentialPair target)
    {
        if (input.LiveCredentials is not null && input.LiveCredentials.Fingerprint == target.Fingerprint)
        {
            return SwitchRefusal.SharesLiveRefreshToken;
        }

        if (input.Live.FreshLockFileName is not null)
        {
            return SwitchRefusal.RefreshLockPresent;
        }

        if (input.TargetHasRecoveryFile)
        {
            return SwitchRefusal.TargetStrandedInRecovery;
        }

        return input.TargetLoginDead || (target.LoginExpiresAt is DateTimeOffset loginExpiresAt && loginExpiresAt <= input.Now)
            ? SwitchRefusal.TargetLoginExpired
            : null;
    }

    private static Result<SwitchPlan, SwitchRefusal> Refuse(SwitchRefusal refusal) =>
        Result<SwitchPlan, SwitchRefusal>.Failure(refusal);
}
