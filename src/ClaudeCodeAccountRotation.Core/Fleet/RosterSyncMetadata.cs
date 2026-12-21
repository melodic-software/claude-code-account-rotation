using System.Collections.Immutable;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Fleet;

/// <summary>
/// Deterministic last-writer-wins logical clock for a single fleet-shared
/// roster field or tombstone: newest UTC instant wins, with ordinal
/// <see cref="MachineId"/> tie-breaking.
/// </summary>
public readonly record struct FieldStamp(DateTimeOffset UpdatedAt, MachineId UpdatedBy) : IComparable<FieldStamp>
{
    public static FieldStamp Zero { get; } = new(DateTimeOffset.MinValue, MachineId.Local);

    public bool IsZero => UpdatedAt == DateTimeOffset.MinValue && UpdatedBy == MachineId.Local;

    public int CompareTo(FieldStamp other)
    {
        int instant = UpdatedAt.CompareTo(other.UpdatedAt);
        return instant != 0
            ? instant
            : string.CompareOrdinal(UpdatedBy.Value, other.UpdatedBy.Value);
    }

    public static bool operator >(FieldStamp left, FieldStamp right) => left.CompareTo(right) > 0;

    public static bool operator <(FieldStamp left, FieldStamp right) => left.CompareTo(right) < 0;

    public static bool operator >=(FieldStamp left, FieldStamp right) => left.CompareTo(right) >= 0;

    public static bool operator <=(FieldStamp left, FieldStamp right) => left.CompareTo(right) <= 0;
}

/// <summary>Which half of a <see cref="CiRole"/> a claim or tombstone refers to.</summary>
public enum CiRoleHalf
{
    Token,
    Key,
}

/// <summary>Composite key identifying one half of one CI funding role.</summary>
public sealed record CiRoleHalfKey(CiRole Role, CiRoleHalf Half);

/// <summary>LWW stamp and tombstone state for one account's claim on one <see cref="CiRoleHalfKey"/>.</summary>
public readonly record struct CiRoleHalfStamp(FieldStamp Stamp, bool IsDeleted = false);

/// <summary>Per-field LWW timestamps for the fleet-shared fields of one <see cref="RosterEntry"/>.</summary>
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
    /// <summary>
    /// Highest deletion tombstone superseded by this entry's incarnation, so
    /// re-added accounts never resurrect stale fields from pre-deletion peers
    /// and 3-peer merges remain strictly associative.
    /// </summary>
    public FieldStamp DeletedBefore { get; init; } = FieldStamp.Zero;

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
            HashCode.Combine(CreatedAt, DeletedBefore, Alias, Paused),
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

/// <summary>90-day deletion tombstone for an account removed from the roster.</summary>
public sealed record AccountTombstone(AccountEmail Email, FieldStamp Deleted)
{
    public DateTimeOffset DeletedAt => Deleted.UpdatedAt;

    public MachineId DeletedBy => Deleted.UpdatedBy;
}

/// <summary>Fleet-wide CRDT sync metadata persisted alongside <see cref="Roster"/>.</summary>
public sealed record RosterSyncMetadata(
    ImmutableDictionary<AccountEmail, RosterEntrySyncMetadata> Entries,
    ImmutableDictionary<AccountEmail, AccountTombstone> Tombstones)
{
    /// <summary>Account and role-half deletion tombstones are retained for 90 days.</summary>
    public static readonly TimeSpan TombstoneRetention = TimeSpan.FromDays(90);

    public static RosterSyncMetadata Empty { get; } = new(
        ImmutableDictionary<AccountEmail, RosterEntrySyncMetadata>.Empty,
        ImmutableDictionary<AccountEmail, AccountTombstone>.Empty);

    public bool IsEmpty => Entries.IsEmpty && Tombstones.IsEmpty;

    public RosterEntrySyncMetadata MetadataFor(AccountEmail email) =>
        Entries.GetValueOrDefault(email) ?? RosterEntrySyncMetadata.Empty;

    /// <summary>Returns a copy with account and role-half tombstones older than <see cref="TombstoneRetention"/> removed.</summary>
    public RosterSyncMetadata PruneExpiredTombstones(DateTimeOffset now)
    {
        ImmutableDictionary<AccountEmail, AccountTombstone>.Builder tombstones =
            ImmutableDictionary.CreateBuilder<AccountEmail, AccountTombstone>();
        foreach ((AccountEmail email, AccountTombstone tombstone) in Tombstones)
        {
            if (now - tombstone.DeletedAt <= TombstoneRetention)
            {
                tombstones[email] = tombstone;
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
                if (!halfStamp.IsDeleted || now - halfStamp.Stamp.UpdatedAt <= TombstoneRetention)
                {
                    halves[key] = halfStamp;
                }
            }

            FieldStamp deletedBefore = !meta.DeletedBefore.IsZero && now - meta.DeletedBefore.UpdatedAt <= TombstoneRetention
                ? meta.DeletedBefore
                : FieldStamp.Zero;

            entries[email] = meta with
            {
                DeletedBefore = deletedBefore,
                CiRoleHalves = halves.ToImmutable(),
            };
        }

        return new RosterSyncMetadata(entries.ToImmutable(), tombstones.ToImmutable());
    }

    public bool Equals(RosterSyncMetadata? other) =>
        ReferenceEquals(this, other)
        || (other is not null
            && RosterEntrySyncMetadata.DictionaryEquals(Entries, other.Entries)
            && RosterEntrySyncMetadata.DictionaryEquals(Tombstones, other.Tombstones));

    public override int GetHashCode() => HashCode.Combine(Entries.Count, Tombstones.Count);
}

/// <summary>A <see cref="Roster"/> paired with its per-field LWW <see cref="RosterSyncMetadata"/>.</summary>
public sealed record RosterSnapshot(Roster Roster, RosterSyncMetadata Metadata)
{
    public static RosterSnapshot Empty { get; } = new(Roster.Empty, RosterSyncMetadata.Empty);
}

/// <summary>Output of <see cref="RosterCrDT.Merge"/>, indicating whether the local state changed.</summary>
public sealed record RosterMergeResult(RosterSnapshot Merged, bool Changed);
