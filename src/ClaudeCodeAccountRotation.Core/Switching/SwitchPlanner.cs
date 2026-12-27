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
            ? input.OutgoingFolderPathOverride ?? CombineProfilePath(input.ProfilesRoot, ProfileFolderName.FromEmail(parkedAs))
            : null;

        return Result<SwitchPlan, SwitchRefusal>.Success(new SwitchPlan(
            outgoing,
            outgoingFolderPath,
            incoming,
            input.Target.FolderPath,
            input.Target.Account));
    }

    public static bool SameDirectory(string first, string second, bool caseInsensitive = false)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        string left = NormalizeDirectoryPath(first);
        string right = NormalizeDirectoryPath(second);
        StringComparison comparison = caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(left, right, comparison);
    }

    internal static string CombineProfilePath(string profilesRoot, string folderName)
    {
        ArgumentNullException.ThrowIfNull(profilesRoot);
        ArgumentNullException.ThrowIfNull(folderName);
        char separator = profilesRoot.Contains('\\', StringComparison.Ordinal) ? '\\' : '/';
        string trimmedRoot = TrimTrailingSeparators(profilesRoot);
        if (trimmedRoot.Length == 0)
        {
            return folderName;
        }

        return trimmedRoot[^1] is '/' or '\\'
            ? trimmedRoot + folderName
            : trimmedRoot + separator + folderName;
    }

    internal static string NormalizeDirectoryPath(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return string.Empty;
        }

        string unified = path.Replace('\\', '/');
        (string prefix, string remainder, bool isRooted) = SplitPathRoot(unified);
        string joined = string.Join('/', NormalizeSegments(remainder, isRooted));
        return prefix + joined;
    }

    private static (string Prefix, string Remainder, bool IsRooted) SplitPathRoot(string unified)
    {
        if (unified.StartsWith("//", StringComparison.Ordinal))
        {
            return ("//", unified.TrimStart('/'), true);
        }

        if (unified.StartsWith('/'))
        {
            return ("/", unified[1..], true);
        }

        if (unified.Length >= 2 && char.IsAsciiLetter(unified[0]) && unified[1] == ':')
        {
            string drive = unified[..2];
            bool driveRooted = unified.Length > 2 && unified[2] == '/';
            string prefix = driveRooted ? drive + "/" : drive;
            return (prefix, unified[2..].TrimStart('/'), driveRooted);
        }

        return (string.Empty, unified, false);
    }

    private static List<string> NormalizeSegments(string remainder, bool isRooted)
    {
        List<string> segments = [];
        foreach (string rawSegment in remainder.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(rawSegment, ".", StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(rawSegment, "..", StringComparison.Ordinal))
            {
                ApplyParentSegment(segments, isRooted);
                continue;
            }

            segments.Add(rawSegment);
        }

        return segments;
    }

    private static void ApplyParentSegment(List<string> segments, bool isRooted)
    {
        if (segments.Count > 0 && !string.Equals(segments[^1], "..", StringComparison.Ordinal))
        {
            segments.RemoveAt(segments.Count - 1);
            return;
        }

        if (!isRooted)
        {
            segments.Add("..");
        }
    }

    private static string TrimTrailingSeparators(string path)
    {
        int end = path.Length;
        while (end > 1 && path[end - 1] is '/' or '\\')
        {
            if (end == 3 && char.IsAsciiLetter(path[0]) && path[1] == ':')
            {
                break;
            }

            end--;
        }

        return path[..end];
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

        if (SameDirectory(input.Target.FolderPath, input.Live.LiveConfigDirectory, input.CaseInsensitivePaths))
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
