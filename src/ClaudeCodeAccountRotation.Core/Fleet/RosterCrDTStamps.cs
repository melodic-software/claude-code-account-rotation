using System.Collections.Immutable;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Fleet;

internal static class RosterCrDTStamps
{
    public static readonly TimeSpan MaxFutureSkew = TimeSpan.FromMinutes(5);

    [Flags]
    internal enum RejectedRemoteFields
    {
        None = 0,
        Alias = 1 << 0,
        Paused = 1 << 1,
        Notes = 1 << 2,
        CiTokenGeneratedOn = 1 << 3,
        CostSettingsConfirmedOn = 1 << 4,
        ApiCreditResetDay = 1 << 5,
        ApiCreditExhaustedAt = 1 << 6,
        SubscriptionStatus = 1 << 7,
    }

    internal static DateTimeOffset MaxAllowedTimestamp(DateTimeOffset now) =>
        DateTimeOffset.MaxValue - now <= MaxFutureSkew
            ? DateTimeOffset.MaxValue
            : now + MaxFutureSkew;

    internal static bool IsFutureStamp(FieldStamp stamp, DateTimeOffset maxAllowed) =>
        !stamp.IsZero && stamp.UpdatedAt > maxAllowed;

    internal static ImmutableDictionary<AccountEmail, AccountTombstone> FilterFutureTombstones(
        ImmutableDictionary<AccountEmail, AccountTombstone> tombstones,
        DateTimeOffset maxAllowed)
    {
        if (tombstones.IsEmpty)
        {
            return tombstones;
        }

        ImmutableDictionary<AccountEmail, AccountTombstone>.Builder retained =
            ImmutableDictionary.CreateBuilder<AccountEmail, AccountTombstone>();
        foreach ((AccountEmail email, AccountTombstone tombstone) in tombstones)
        {
            if (IsFutureStamp(tombstone.Deleted, maxAllowed))
            {
                continue;
            }

            retained[email] = tombstone.WithRoleHalvesWhere(stamp => !IsFutureStamp(stamp, maxAllowed));
        }

        return retained.ToImmutable();
    }

    internal static (RosterEntry? Entry, RosterEntrySyncMetadata Metadata, RejectedRemoteFields Rejected) SanitizeRemoteAccount(
        RosterEntry? remoteEntry,
        RosterEntrySyncMetadata remoteMeta,
        DateTimeOffset maxAllowed)
    {
        if (remoteEntry is null || IsFutureStamp(remoteMeta.CreatedAt, maxAllowed))
        {
            return (null, RosterEntrySyncMetadata.Empty, RejectedRemoteFields.None);
        }

        RejectedRemoteFields rejected = RejectedRemoteFields.None;
        FieldStamp deletedBefore = IsFutureStamp(remoteMeta.DeletedBefore, maxAllowed)
            ? FieldStamp.Zero
            : remoteMeta.DeletedBefore;

        (string? alias, FieldStamp aliasStamp) =
            Screen(remoteEntry.Alias, remoteMeta.Alias, RejectedRemoteFields.Alias, maxAllowed, ref rejected);
        (bool paused, FieldStamp pausedStamp) =
            Screen(remoteEntry.Paused, remoteMeta.Paused, RejectedRemoteFields.Paused, maxAllowed, ref rejected);
        (string? notes, FieldStamp notesStamp) =
            Screen(remoteEntry.Notes, remoteMeta.Notes, RejectedRemoteFields.Notes, maxAllowed, ref rejected);
        (DateOnly? ciTokenGeneratedOn, FieldStamp ciTokenStamp) =
            Screen(remoteEntry.CiTokenGeneratedOn, remoteMeta.CiTokenGeneratedOn, RejectedRemoteFields.CiTokenGeneratedOn, maxAllowed, ref rejected);
        (DateOnly? costConfirmed, FieldStamp costStamp) =
            Screen(remoteEntry.CostSettingsConfirmedOn, remoteMeta.CostSettingsConfirmedOn, RejectedRemoteFields.CostSettingsConfirmedOn, maxAllowed, ref rejected);
        (int? resetDay, FieldStamp resetDayStamp) =
            Screen(remoteEntry.ApiCreditResetDay, remoteMeta.ApiCreditResetDay, RejectedRemoteFields.ApiCreditResetDay, maxAllowed, ref rejected);
        (DateTimeOffset? exhaustedAt, FieldStamp exhaustedStamp) =
            Screen(remoteEntry.ApiCreditExhaustedAt, remoteMeta.ApiCreditExhaustedAt, RejectedRemoteFields.ApiCreditExhaustedAt, maxAllowed, ref rejected);
        (SubscriptionStatus subscriptionStatus, FieldStamp subscriptionStatusStamp) =
            Screen(remoteEntry.SubscriptionStatus, remoteMeta.SubscriptionStatus, RejectedRemoteFields.SubscriptionStatus, maxAllowed, ref rejected);

        (ImmutableDictionary<CiRoleHalfKey, CiRoleHalfStamp> retainedHalfStamps, HashSet<CiRoleHalfKey> rejectedHalves) =
            ScreenHalfStamps(remoteMeta.CiRoleHalves, maxAllowed);
        ImmutableArray<CiRoleAssignment> sanitizedRoles = remoteEntry.CiRoles;
        if (rejectedHalves.Count > 0)
        {
            sanitizedRoles = WithoutHalves(remoteEntry.CiRoles, rejectedHalves);
            bool lostEveryTokenHalf = remoteEntry.HasTokenHalf && !sanitizedRoles.Any(static role => role.HasToken);
            if (lostEveryTokenHalf && ciTokenStamp.IsZero)
            {
                ciTokenGeneratedOn = null;
            }
        }

        RosterEntry sanitizedEntry = remoteEntry with
        {
            Alias = alias,
            Paused = paused,
            Notes = notes,
            CiTokenGeneratedOn = ciTokenGeneratedOn,
            CostSettingsConfirmedOn = costConfirmed,
            ApiCreditResetDay = resetDay,
            ApiCreditExhaustedAt = exhaustedAt,
            SubscriptionStatus = subscriptionStatus,
            CiRoles = sanitizedRoles,
        };

        RosterEntrySyncMetadata sanitizedMeta = new(
            CreatedAt: remoteMeta.CreatedAt,
            Alias: aliasStamp,
            Paused: pausedStamp,
            Notes: notesStamp,
            CiTokenGeneratedOn: ciTokenStamp,
            CostSettingsConfirmedOn: costStamp,
            ApiCreditResetDay: resetDayStamp,
            ApiCreditExhaustedAt: exhaustedStamp,
            CiRoleHalves: retainedHalfStamps)
        {
            DeletedBefore = deletedBefore,
            SubscriptionStatus = subscriptionStatusStamp,
        };

        return (sanitizedEntry, sanitizedMeta, rejected);
    }

    private static (ImmutableDictionary<CiRoleHalfKey, CiRoleHalfStamp> Retained, HashSet<CiRoleHalfKey> Rejected) ScreenHalfStamps(
        ImmutableDictionary<CiRoleHalfKey, CiRoleHalfStamp> stamps,
        DateTimeOffset maxAllowed)
    {
        ImmutableDictionary<CiRoleHalfKey, CiRoleHalfStamp>.Builder retained =
            ImmutableDictionary.CreateBuilder<CiRoleHalfKey, CiRoleHalfStamp>();
        HashSet<CiRoleHalfKey> rejected = [];
        foreach ((CiRoleHalfKey key, CiRoleHalfStamp halfStamp) in stamps)
        {
            if (IsFutureStamp(halfStamp.Stamp, maxAllowed))
            {
                rejected.Add(key);
            }
            else
            {
                retained[key] = halfStamp;
            }
        }

        return (retained.ToImmutable(), rejected);
    }

    private static ImmutableArray<CiRoleAssignment> WithoutHalves(ImmutableArray<CiRoleAssignment> roles, HashSet<CiRoleHalfKey> rejected) =>
    [
        .. roles
            .Select(assignment => assignment.WithoutHalves(
                rejected.Contains(new CiRoleHalfKey(assignment.Role, CiRoleHalf.Token)),
                rejected.Contains(new CiRoleHalfKey(assignment.Role, CiRoleHalf.Key))))
            .OfType<CiRoleAssignment>(),
    ];

    private static (T? Value, FieldStamp Stamp) Screen<T>(
        T? value,
        FieldStamp stamp,
        RejectedRemoteFields field,
        DateTimeOffset maxAllowed,
        ref RejectedRemoteFields rejected)
    {
        if (!IsFutureStamp(stamp, maxAllowed))
        {
            return (value, stamp);
        }

        rejected |= field;
        return (default, FieldStamp.Zero);
    }

    internal static (string? Value, FieldStamp Stamp) MergeString(
        string? localValue,
        FieldStamp localStamp,
        string? remoteValue,
        FieldStamp remoteStamp)
    {
        int compare = remoteStamp.CompareTo(localStamp);
        if (compare > 0)
        {
            return (remoteValue, remoteStamp);
        }

        if (compare < 0)
        {
            return (localValue, localStamp);
        }

        if (localValue is null && remoteValue is not null)
        {
            return (remoteValue, remoteStamp);
        }

        if (remoteValue is null)
        {
            return (localValue, localStamp);
        }

        return string.CompareOrdinal(remoteValue, localValue) > 0
            ? (remoteValue, remoteStamp)
            : (localValue, localStamp);
    }

    internal static (bool Value, FieldStamp Stamp) MergeBool(
        bool localValue,
        FieldStamp localStamp,
        bool remoteValue,
        FieldStamp remoteStamp)
    {
        int compare = remoteStamp.CompareTo(localStamp);
        if (compare > 0)
        {
            return (remoteValue, remoteStamp);
        }

        if (compare < 0)
        {
            return (localValue, localStamp);
        }

        return (localValue || remoteValue, localStamp);
    }

    internal static (SubscriptionStatus Value, FieldStamp Stamp) MergeSubscriptionStatus(
        SubscriptionStatus localValue,
        FieldStamp localStamp,
        SubscriptionStatus remoteValue,
        FieldStamp remoteStamp)
    {
        int compare = remoteStamp.CompareTo(localStamp);
        if (compare > 0)
        {
            return (remoteValue, remoteStamp);
        }

        if (compare < 0)
        {
            return (localValue, localStamp);
        }

        return ((SubscriptionStatus)Math.Max((int)localValue, (int)remoteValue), localStamp);
    }

    internal static (T? Value, FieldStamp Stamp) MergeNullable<T>(
        T? localValue,
        FieldStamp localStamp,
        T? remoteValue,
        FieldStamp remoteStamp)
        where T : struct, IComparable<T>
    {
        int compare = remoteStamp.CompareTo(localStamp);
        if (compare > 0)
        {
            return (remoteValue, remoteStamp);
        }

        if (compare < 0)
        {
            return (localValue, localStamp);
        }

        if (localValue is not T lv)
        {
            return (remoteValue, remoteStamp);
        }

        if (remoteValue is not T rv)
        {
            return (localValue, localStamp);
        }

        return rv.CompareTo(lv) > 0
            ? (remoteValue, remoteStamp)
            : (localValue, localStamp);
    }

    internal static FieldStamp ResolveEffectiveDeletion(
        AccountTombstone? tombstone,
        FieldStamp localDeletedBefore,
        FieldStamp remoteDeletedBefore,
        DateTimeOffset now)
    {
        FieldStamp effective = tombstone?.Deleted ?? FieldStamp.Zero;
        if (!localDeletedBefore.IsZero && RosterSyncMetadata.IsRetained(localDeletedBefore, now))
        {
            effective = MaxStamp(effective, localDeletedBefore);
        }

        if (!remoteDeletedBefore.IsZero && RosterSyncMetadata.IsRetained(remoteDeletedBefore, now))
        {
            effective = MaxStamp(effective, remoteDeletedBefore);
        }

        return effective;
    }

    internal static FieldStamp ResolveCreatedAt(
        RosterEntry? localEntry,
        RosterEntrySyncMetadata localMeta,
        RosterEntry? remoteEntry,
        RosterEntrySyncMetadata remoteMeta)
    {
        if (localEntry is not null && remoteEntry is not null)
        {
            return MaxStamp(localMeta.CreatedAt, remoteMeta.CreatedAt);
        }

        return localEntry is null ? remoteMeta.CreatedAt : localMeta.CreatedAt;
    }

    internal static FieldStamp MaxStamp(FieldStamp left, FieldStamp right) =>
        right > left ? right : left;

    internal static void KeepNewest(
        ImmutableDictionary<CiRoleHalfKey, FieldStamp>.Builder target,
        CiRoleHalfKey key,
        FieldStamp stamp)
    {
        if (!target.TryGetValue(key, out FieldStamp existing) || stamp > existing)
        {
            target[key] = stamp;
        }
    }

    internal static FieldStamp LiveStamp(ImmutableDictionary<CiRoleHalfKey, CiRoleHalfStamp> stamps, CiRoleHalfKey key) =>
        stamps.TryGetValue(key, out CiRoleHalfStamp halfStamp) && !halfStamp.IsDeleted ? halfStamp.Stamp : FieldStamp.Zero;
}
