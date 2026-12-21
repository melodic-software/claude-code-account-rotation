using System.Collections.Immutable;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Fleet;

public static partial class RosterCrDT
{
    /// <summary>Maximum allowed future clock skew on incoming remote CRDT stamps and tombstones.</summary>
    public static readonly TimeSpan MaxFutureSkew = TimeSpan.FromMinutes(5);

    [Flags]
    private enum RejectedRemoteFields
    {
        None = 0,
        Alias = 1 << 0,
        Paused = 1 << 1,
        Notes = 1 << 2,
        CiTokenGeneratedOn = 1 << 3,
        CostSettingsConfirmedOn = 1 << 4,
        ApiCreditResetDay = 1 << 5,
        ApiCreditExhaustedAt = 1 << 6,
    }

    private static DateTimeOffset MaxAllowedTimestamp(DateTimeOffset now) =>
        DateTimeOffset.MaxValue - now <= MaxFutureSkew
            ? DateTimeOffset.MaxValue
            : now + MaxFutureSkew;

    private static bool IsFutureStamp(FieldStamp stamp, DateTimeOffset maxAllowed) =>
        !stamp.IsZero && stamp.UpdatedAt > maxAllowed;

    private static ImmutableDictionary<AccountEmail, AccountTombstone> FilterFutureTombstones(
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

            if (tombstone.DeletedCiRoleHalves.IsEmpty)
            {
                retained[email] = tombstone;
                continue;
            }

            ImmutableDictionary<CiRoleHalfKey, FieldStamp>.Builder retainedHalves =
                ImmutableDictionary.CreateBuilder<CiRoleHalfKey, FieldStamp>();
            foreach ((CiRoleHalfKey key, FieldStamp halfStamp) in tombstone.DeletedCiRoleHalves)
            {
                if (!IsFutureStamp(halfStamp, maxAllowed))
                {
                    retainedHalves[key] = halfStamp;
                }
            }

            retained[email] = tombstone with { DeletedCiRoleHalves = retainedHalves.ToImmutable() };
        }

        return retained.ToImmutable();
    }

    private static (RosterEntry? Entry, RosterEntrySyncMetadata Metadata, RejectedRemoteFields Rejected) SanitizeRemoteAccount(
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

        FieldStamp aliasStamp = remoteMeta.Alias;
        string? alias = remoteEntry.Alias;
        if (IsFutureStamp(aliasStamp, maxAllowed))
        {
            rejected |= RejectedRemoteFields.Alias;
            alias = null;
            aliasStamp = FieldStamp.Zero;
        }

        FieldStamp pausedStamp = remoteMeta.Paused;
        bool paused = remoteEntry.Paused;
        if (IsFutureStamp(pausedStamp, maxAllowed))
        {
            rejected |= RejectedRemoteFields.Paused;
            paused = false;
            pausedStamp = FieldStamp.Zero;
        }

        FieldStamp notesStamp = remoteMeta.Notes;
        string? notes = remoteEntry.Notes;
        if (IsFutureStamp(notesStamp, maxAllowed))
        {
            rejected |= RejectedRemoteFields.Notes;
            notes = null;
            notesStamp = FieldStamp.Zero;
        }

        FieldStamp ciTokenStamp = remoteMeta.CiTokenGeneratedOn;
        DateOnly? ciTokenGeneratedOn = remoteEntry.CiTokenGeneratedOn;
        if (IsFutureStamp(ciTokenStamp, maxAllowed))
        {
            rejected |= RejectedRemoteFields.CiTokenGeneratedOn;
            ciTokenGeneratedOn = null;
            ciTokenStamp = FieldStamp.Zero;
        }

        FieldStamp costStamp = remoteMeta.CostSettingsConfirmedOn;
        DateOnly? costConfirmed = remoteEntry.CostSettingsConfirmedOn;
        if (IsFutureStamp(costStamp, maxAllowed))
        {
            rejected |= RejectedRemoteFields.CostSettingsConfirmedOn;
            costConfirmed = null;
            costStamp = FieldStamp.Zero;
        }

        FieldStamp resetDayStamp = remoteMeta.ApiCreditResetDay;
        int? resetDay = remoteEntry.ApiCreditResetDay;
        if (IsFutureStamp(resetDayStamp, maxAllowed))
        {
            rejected |= RejectedRemoteFields.ApiCreditResetDay;
            resetDay = null;
            resetDayStamp = FieldStamp.Zero;
        }

        FieldStamp exhaustedStamp = remoteMeta.ApiCreditExhaustedAt;
        DateTimeOffset? exhaustedAt = remoteEntry.ApiCreditExhaustedAt;
        if (IsFutureStamp(exhaustedStamp, maxAllowed))
        {
            rejected |= RejectedRemoteFields.ApiCreditExhaustedAt;
            exhaustedAt = null;
            exhaustedStamp = FieldStamp.Zero;
        }

        HashSet<CiRoleHalfKey>? rejectedHalves = null;
        ImmutableDictionary<CiRoleHalfKey, CiRoleHalfStamp>.Builder retainedHalfStamps =
            ImmutableDictionary.CreateBuilder<CiRoleHalfKey, CiRoleHalfStamp>();
        foreach ((CiRoleHalfKey key, CiRoleHalfStamp halfStamp) in remoteMeta.CiRoleHalves)
        {
            if (IsFutureStamp(halfStamp.Stamp, maxAllowed))
            {
                rejectedHalves ??= [];
                rejectedHalves.Add(key);
            }
            else
            {
                retainedHalfStamps[key] = halfStamp;
            }
        }

        ImmutableArray<CiRoleAssignment> sanitizedRoles = remoteEntry.CiRoles;
        if (rejectedHalves is not null)
        {
            bool strippedTokenHalf = false;
            List<CiRoleAssignment> keptRoles = [];
            foreach (CiRoleAssignment assignment in remoteEntry.CiRoles)
            {
                bool dropToken = rejectedHalves.Contains(new CiRoleHalfKey(assignment.Role, CiRoleHalf.Token));
                bool dropKey = rejectedHalves.Contains(new CiRoleHalfKey(assignment.Role, CiRoleHalf.Key));
                if (dropToken && assignment.HasToken)
                {
                    strippedTokenHalf = true;
                }

                CiRoleAssignment filtered = assignment with
                {
                    TokenSetOn = dropToken ? null : assignment.TokenSetOn,
                    TokenSetAt = dropToken ? null : assignment.TokenSetAt,
                    KeySetOn = dropKey ? null : assignment.KeySetOn,
                    KeySetAt = dropKey ? null : assignment.KeySetAt,
                };
                if (filtered.HasToken || filtered.HasKey)
                {
                    keptRoles.Add(filtered);
                }
            }

            sanitizedRoles = [.. keptRoles];
            if (strippedTokenHalf && !sanitizedRoles.Any(static r => r.HasToken) && ciTokenStamp.IsZero)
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
            CiRoleHalves: retainedHalfStamps.ToImmutable())
        {
            DeletedBefore = deletedBefore,
        };

        return (sanitizedEntry, sanitizedMeta, rejected);
    }

    private static (string? Value, FieldStamp Stamp) MergeString(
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

    private static (bool Value, FieldStamp Stamp) MergeBool(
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

    private static (DateOnly? Value, FieldStamp Stamp) MergeDateOnly(
        DateOnly? localValue,
        FieldStamp localStamp,
        DateOnly? remoteValue,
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

        if (localValue is not DateOnly lv)
        {
            return (remoteValue, remoteStamp);
        }

        if (remoteValue is not DateOnly rv)
        {
            return (localValue, localStamp);
        }

        return rv > lv
            ? (remoteValue, remoteStamp)
            : (localValue, localStamp);
    }

    private static (int? Value, FieldStamp Stamp) MergeInt(
        int? localValue,
        FieldStamp localStamp,
        int? remoteValue,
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

        if (localValue is not int lv)
        {
            return (remoteValue, remoteStamp);
        }

        if (remoteValue is not int rv)
        {
            return (localValue, localStamp);
        }

        return rv > lv
            ? (remoteValue, remoteStamp)
            : (localValue, localStamp);
    }

    private static (DateTimeOffset? Value, FieldStamp Stamp) MergeInstant(
        DateTimeOffset? localValue,
        FieldStamp localStamp,
        DateTimeOffset? remoteValue,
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

        if (localValue is not DateTimeOffset lv)
        {
            return (remoteValue, remoteStamp);
        }

        if (remoteValue is not DateTimeOffset rv)
        {
            return (localValue, localStamp);
        }

        return rv > lv
            ? (remoteValue, remoteStamp)
            : (localValue, localStamp);
    }

    private static FieldStamp ResolveEffectiveDeletion(
        AccountTombstone? tombstone,
        FieldStamp localDeletedBefore,
        FieldStamp remoteDeletedBefore,
        DateTimeOffset now)
    {
        FieldStamp effective = tombstone?.Deleted ?? FieldStamp.Zero;
        if (!localDeletedBefore.IsZero && now - localDeletedBefore.UpdatedAt <= RosterSyncMetadata.TombstoneRetention)
        {
            effective = MaxStamp(effective, localDeletedBefore);
        }

        if (!remoteDeletedBefore.IsZero && now - remoteDeletedBefore.UpdatedAt <= RosterSyncMetadata.TombstoneRetention)
        {
            effective = MaxStamp(effective, remoteDeletedBefore);
        }

        return effective;
    }

    private static FieldStamp ResolveCreatedAt(
        RosterEntry? localEntry,
        RosterEntrySyncMetadata localMeta,
        RosterEntry? remoteEntry,
        RosterEntrySyncMetadata remoteMeta)
    {
        if (localEntry is not null && remoteEntry is not null)
        {
            return MaxStamp(localMeta.CreatedAt, remoteMeta.CreatedAt);
        }

        return localEntry is not null ? localMeta.CreatedAt : remoteMeta.CreatedAt;
    }

    private static FieldStamp MaxStamp(FieldStamp left, FieldStamp right) =>
        right > left ? right : left;
}
