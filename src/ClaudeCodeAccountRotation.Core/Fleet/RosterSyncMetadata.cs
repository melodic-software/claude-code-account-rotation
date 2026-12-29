using System.Collections.Immutable;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Fleet;

public readonly record struct FieldStamp(DateTimeOffset UpdatedAt, MachineId UpdatedBy) : IComparable<FieldStamp>
{
    public static FieldStamp Zero { get; } = new(DateTimeOffset.MinValue, MachineId.Local);

    public bool IsZero => UpdatedAt == DateTimeOffset.MinValue && UpdatedBy == MachineId.Local;

    public int CompareTo(FieldStamp other)
    {
        int instant = UpdatedAt.CompareTo(other.UpdatedAt);
        return instant == 0
            ? string.CompareOrdinal(UpdatedBy.Value, other.UpdatedBy.Value)
            : instant;
    }

    public static bool operator >(FieldStamp left, FieldStamp right) => left.CompareTo(right) > 0;

    public static bool operator <(FieldStamp left, FieldStamp right) => left.CompareTo(right) < 0;

    public static bool operator >=(FieldStamp left, FieldStamp right) => left.CompareTo(right) >= 0;

    public static bool operator <=(FieldStamp left, FieldStamp right) => left.CompareTo(right) <= 0;
}

public enum CiRoleHalf
{
    Token,
    Key,
}

public sealed record CiRoleHalfKey(CiRole Role, CiRoleHalf Half);

public readonly record struct CiRoleHalfStamp(FieldStamp Stamp, bool IsDeleted = false);

public sealed record RosterEntrySyncMetadata(
    FieldStamp CreatedAt,
    FieldStamp Alias,
    FieldStamp Paused,
    FieldStamp Notes,
    FieldStamp CiTokenGeneratedOn,
    FieldStamp CostSettingsConfirmedOn,
    FieldStamp ApiCreditResetDay,
    FieldStamp ApiCreditExhaustedAt,
    ImmutableDictionary<CiRoleHalfKey, CiRoleHalfStamp> CiRoleHalves)
{
    public FieldStamp DeletedBefore { get; init; } = FieldStamp.Zero;

    public FieldStamp SubscriptionStatus { get; init; } = FieldStamp.Zero;

    public static RosterEntrySyncMetadata Empty { get; } = new(
        FieldStamp.Zero,
        FieldStamp.Zero,
        FieldStamp.Zero,
        FieldStamp.Zero,
        FieldStamp.Zero,
        FieldStamp.Zero,
        FieldStamp.Zero,
        FieldStamp.Zero,
        ImmutableDictionary<CiRoleHalfKey, CiRoleHalfStamp>.Empty);

    public bool Equals(RosterEntrySyncMetadata? other) =>
        ReferenceEquals(this, other)
        || (other is not null
            && CreatedAt == other.CreatedAt
            && DeletedBefore == other.DeletedBefore
            && SubscriptionStatus == other.SubscriptionStatus
            && Alias == other.Alias
            && Paused == other.Paused
            && Notes == other.Notes
            && CiTokenGeneratedOn == other.CiTokenGeneratedOn
            && CostSettingsConfirmedOn == other.CostSettingsConfirmedOn
            && ApiCreditResetDay == other.ApiCreditResetDay
            && ApiCreditExhaustedAt == other.ApiCreditExhaustedAt
            && DictionaryEquals(CiRoleHalves, other.CiRoleHalves));

    public override int GetHashCode() =>
        HashCode.Combine(
            HashCode.Combine(CreatedAt, DeletedBefore, SubscriptionStatus, Alias, Paused),
            HashCode.Combine(Notes, CiTokenGeneratedOn, CostSettingsConfirmedOn, ApiCreditResetDay, ApiCreditExhaustedAt));

    internal static bool DictionaryEquals<TKey, TValue>(
        ImmutableDictionary<TKey, TValue> left,
        ImmutableDictionary<TKey, TValue> right)
        where TKey : notnull
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left.Count != right.Count)
        {
            return false;
        }

        EqualityComparer<TValue> comparer = EqualityComparer<TValue>.Default;
        foreach ((TKey key, TValue value) in left)
        {
            if (!right.TryGetValue(key, out TValue? otherValue) || !comparer.Equals(value, otherValue))
            {
                return false;
            }
        }

        return true;
    }
}

public sealed record AccountTombstone(
    AccountEmail Email,
    FieldStamp Deleted,
    ImmutableDictionary<CiRoleHalfKey, FieldStamp>? DeletedCiRoleHalves = null)
{
    public ImmutableDictionary<CiRoleHalfKey, FieldStamp> DeletedCiRoleHalves { get; init; } =
        DeletedCiRoleHalves ?? ImmutableDictionary<CiRoleHalfKey, FieldStamp>.Empty;

    public DateTimeOffset DeletedAt => Deleted.UpdatedAt;

    internal AccountTombstone WithRoleHalvesWhere(Func<FieldStamp, bool> keep) =>
        this with
        {
            DeletedCiRoleHalves = DeletedCiRoleHalves.RemoveRange(
                DeletedCiRoleHalves.Where(half => !keep(half.Value)).Select(static half => half.Key)),
        };

    public bool Equals(AccountTombstone? other) =>
        ReferenceEquals(this, other)
        || (other is not null
            && Email == other.Email
            && Deleted == other.Deleted
            && RosterEntrySyncMetadata.DictionaryEquals(DeletedCiRoleHalves, other.DeletedCiRoleHalves));

    public override int GetHashCode() => HashCode.Combine(Email, Deleted, DeletedCiRoleHalves.Count);
}

public sealed record RosterSyncMetadata(
    ImmutableDictionary<AccountEmail, RosterEntrySyncMetadata> Entries,
    ImmutableDictionary<AccountEmail, AccountTombstone> Tombstones)
{
    public static readonly TimeSpan TombstoneRetention = TimeSpan.FromDays(90);

    public static RosterSyncMetadata Empty { get; } = new(
        ImmutableDictionary<AccountEmail, RosterEntrySyncMetadata>.Empty,
        ImmutableDictionary<AccountEmail, AccountTombstone>.Empty);

    public bool IsEmpty =>
        !Entries.Values.Any(static meta => !meta.Equals(RosterEntrySyncMetadata.Empty))
        && Tombstones.IsEmpty;

    public RosterEntrySyncMetadata MetadataFor(AccountEmail email) =>
        Entries.GetValueOrDefault(email) ?? RosterEntrySyncMetadata.Empty;

    public RosterSyncMetadata PruneExpiredTombstones(DateTimeOffset now)
    {
        ImmutableDictionary<AccountEmail, AccountTombstone>.Builder tombstones =
            ImmutableDictionary.CreateBuilder<AccountEmail, AccountTombstone>();
        foreach ((AccountEmail email, AccountTombstone tombstone) in Tombstones)
        {
            if (IsRetained(tombstone.Deleted, now))
            {
                tombstones[email] = tombstone.WithRoleHalvesWhere(stamp => IsRetained(stamp, now));
            }
        }

        ImmutableDictionary<AccountEmail, RosterEntrySyncMetadata>.Builder entries =
            ImmutableDictionary.CreateBuilder<AccountEmail, RosterEntrySyncMetadata>();
        foreach ((AccountEmail email, RosterEntrySyncMetadata meta) in Entries)
        {
            ImmutableDictionary<CiRoleHalfKey, CiRoleHalfStamp>.Builder halves =
                ImmutableDictionary.CreateBuilder<CiRoleHalfKey, CiRoleHalfStamp>();
            foreach ((CiRoleHalfKey key, CiRoleHalfStamp halfStamp) in meta.CiRoleHalves)
            {
                if (!halfStamp.IsDeleted || IsRetained(halfStamp.Stamp, now))
                {
                    halves[key] = halfStamp;
                }
            }

            FieldStamp deletedBefore = !meta.DeletedBefore.IsZero && IsRetained(meta.DeletedBefore, now)
                ? meta.DeletedBefore
                : FieldStamp.Zero;

            RosterEntrySyncMetadata prunedEntry = meta with
            {
                DeletedBefore = deletedBefore,
                CiRoleHalves = halves.ToImmutable(),
            };
            if (!prunedEntry.Equals(RosterEntrySyncMetadata.Empty))
            {
                entries[email] = prunedEntry;
            }
        }

        return new RosterSyncMetadata(entries.ToImmutable(), tombstones.ToImmutable());
    }

    internal static bool IsRetained(FieldStamp stamp, DateTimeOffset now) => now - stamp.UpdatedAt <= TombstoneRetention;

    public bool Equals(RosterSyncMetadata? other) =>
        ReferenceEquals(this, other)
        || (other is not null
            && NonEmptyEntriesEqual(Entries, other.Entries)
            && RosterEntrySyncMetadata.DictionaryEquals(Tombstones, other.Tombstones));

    public override int GetHashCode() =>
        HashCode.Combine(
            Entries.Values.Count(static meta => !meta.Equals(RosterEntrySyncMetadata.Empty)),
            Tombstones.Count);

    private static bool NonEmptyEntriesEqual(
        ImmutableDictionary<AccountEmail, RosterEntrySyncMetadata> left,
        ImmutableDictionary<AccountEmail, RosterEntrySyncMetadata> right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        int leftNonEmpty = 0;
        foreach ((AccountEmail key, RosterEntrySyncMetadata value) in left)
        {
            if (value.Equals(RosterEntrySyncMetadata.Empty))
            {
                continue;
            }

            leftNonEmpty++;
            if (!right.TryGetValue(key, out RosterEntrySyncMetadata? otherValue) || !value.Equals(otherValue))
            {
                return false;
            }
        }

        int rightNonEmpty = right.Values.Count(static value => !value.Equals(RosterEntrySyncMetadata.Empty));
        return leftNonEmpty == rightNonEmpty;
    }
}

public sealed record RosterSnapshot(Roster Roster, RosterSyncMetadata Metadata)
{
    public static RosterSnapshot Empty { get; } = new(Roster.Empty, RosterSyncMetadata.Empty);
}

public sealed record RosterMergeResult(RosterSnapshot Merged, bool Changed);
