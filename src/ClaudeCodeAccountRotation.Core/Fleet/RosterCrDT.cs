using System.Collections.Immutable;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Fleet;

/// <summary>
/// Pure, deterministic per-field LWW CRDT merge engine for fleet-shared
/// <see cref="Roster"/> state. Preserves machine-local fields strictly untouched
/// and enforces both cross-account exclusivity invariants from <see cref="Roster.With"/>
/// (<see cref="RosterEntry.CiRoles"/> per <c>(CiRole, Half)</c> and standalone
/// <see cref="RosterEntry.CiTokenGeneratedOn"/> when <c>CiRoles</c> is empty).
/// </summary>
public static partial class RosterCrDT
{
    /// <summary>Clears all strictly machine-local fields before sharing an entry with remote peers.</summary>
    public static RosterEntry StripMachineLocalFields(RosterEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return WithMachineLocalFieldsFrom(entry, source: null);
    }

    /// <summary>Returns a peer-safe copy of <paramref name="snapshot"/> with all machine-local fields cleared.</summary>
    public static RosterSnapshot StripMachineLocalFields(RosterSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new RosterSnapshot(
            new Roster(snapshot.Roster.Entries.Select(StripMachineLocalFields)),
            snapshot.Metadata);
    }

    /// <summary>
    /// Computes updated per-field LWW metadata and account/role-half tombstones
    /// for a local mutation from <paramref name="before"/> to <paramref name="after"/>.
    /// </summary>
    public static RosterSyncMetadata RecordLocalMutation(
        Roster before,
        RosterSyncMetadata beforeMeta,
        Roster after,
        FieldStamp stamp)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(beforeMeta);
        ArgumentNullException.ThrowIfNull(after);

        var entries = beforeMeta.Entries.ToBuilder();
        var tombstones = beforeMeta.Tombstones.ToBuilder();

        foreach (RosterEntry updated in after.Entries)
        {
            RosterEntry? previous = before.Find(updated.Email);
            beforeMeta.Tombstones.TryGetValue(updated.Email, out AccountTombstone? priorTombstone);
            tombstones.Remove(updated.Email);

            if (previous is null)
            {
                FieldStamp deletedBefore = priorTombstone is not null && stamp > priorTombstone.Deleted
                    ? priorTombstone.Deleted
                    : FieldStamp.Zero;
                entries[updated.Email] = StampNewEntry(updated, stamp, deletedBefore, priorTombstone);
            }
            else
            {
                RosterEntrySyncMetadata prevMeta = beforeMeta.MetadataFor(updated.Email);
                entries[updated.Email] = StampEditedEntry(previous, prevMeta, updated, stamp);
            }
        }

        foreach (RosterEntry removed in before.Entries.Where(entry => after.Find(entry.Email) is null))
        {
            RosterEntrySyncMetadata prevMeta = beforeMeta.MetadataFor(removed.Email);
            ImmutableDictionary<CiRoleHalfKey, FieldStamp>.Builder deletedHalves =
                ImmutableDictionary.CreateBuilder<CiRoleHalfKey, FieldStamp>();
            foreach (CiRoleHalfKey key in ExtractHalves(removed).Keys)
            {
                deletedHalves[key] = stamp;
            }

            foreach ((CiRoleHalfKey key, CiRoleHalfStamp halfStamp) in prevMeta.CiRoleHalves)
            {
                KeepNewest(deletedHalves, key, halfStamp.IsDeleted ? halfStamp.Stamp : MaxStamp(halfStamp.Stamp, stamp));
            }

            entries.Remove(removed.Email);
            tombstones[removed.Email] = new AccountTombstone(removed.Email, stamp, deletedHalves.ToImmutable());
        }

        return new RosterSyncMetadata(entries.ToImmutable(), tombstones.ToImmutable())
            .PruneExpiredTombstones(stamp.UpdatedAt);
    }

    /// <summary>
    /// Deterministically merges <paramref name="remote"/> into <paramref name="local"/>
    /// at <paramref name="now"/>, preserving all machine-local fields from
    /// <paramref name="local"/> and enforcing cross-account CI exclusivity invariants.
    /// </summary>
    public static RosterMergeResult Merge(
        RosterSnapshot local,
        RosterSnapshot remote,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);

        DateTimeOffset maxAllowed = MaxAllowedTimestamp(now);
        ImmutableDictionary<AccountEmail, AccountTombstone> sanitizedRemoteTombstones =
            FilterFutureTombstones(remote.Metadata.Tombstones, maxAllowed);
        Dictionary<AccountEmail, AccountTombstone> mergedTombstones = MergeActiveTombstones(
            local.Metadata.Tombstones,
            sanitizedRemoteTombstones,
            now);

        HashSet<AccountEmail> allEmails =
        [
            .. local.Roster.Entries.Select(static e => e.Email),
            .. remote.Roster.Entries.Select(static e => e.Email),
        ];

        List<WorkingAccount> working = [];
        foreach (AccountEmail email in allEmails.OrderBy(static e => e.Value, StringComparer.Ordinal))
        {
            RosterEntry? localEntry = local.Roster.Find(email);
            RosterEntrySyncMetadata localMeta = local.Metadata.MetadataFor(email);
            (RosterEntry? remoteEntry, RosterEntrySyncMetadata remoteMeta, RejectedRemoteFields rejectedRemote) =
                SanitizeRemoteAccount(remote.Roster.Find(email), remote.Metadata.MetadataFor(email), maxAllowed);

            mergedTombstones.TryGetValue(email, out AccountTombstone? tombstone);
            FieldStamp effectiveDeletion = ResolveEffectiveDeletion(
                tombstone,
                localEntry is not null ? localMeta.DeletedBefore : FieldStamp.Zero,
                remoteEntry is not null ? remoteMeta.DeletedBefore : FieldStamp.Zero,
                now);

            bool localAlive = localEntry is not null && (effectiveDeletion.IsZero || localMeta.CreatedAt > effectiveDeletion);
            bool remoteAlive = remoteEntry is not null && (effectiveDeletion.IsZero || remoteMeta.CreatedAt > effectiveDeletion);

            if (!localAlive && !remoteAlive)
            {
                if (tombstone is not null)
                {
                    mergedTombstones[email] = FoldDeletedRoleHalves(
                        tombstone,
                        effectiveDeletion,
                        localEntry,
                        localMeta,
                        remoteEntry,
                        remoteMeta,
                        now);
                }

                continue;
            }

            mergedTombstones.Remove(email);

            RosterEntry? effectiveLocal = localAlive ? localEntry : null;
            RosterEntrySyncMetadata effectiveLocalMeta = localAlive ? localMeta : RosterEntrySyncMetadata.Empty;
            RosterEntry? effectiveRemote = remoteAlive ? remoteEntry : null;
            RosterEntrySyncMetadata effectiveRemoteMeta = remoteAlive ? remoteMeta : RosterEntrySyncMetadata.Empty;
            FieldStamp createdAt = ResolveCreatedAt(effectiveLocal, effectiveLocalMeta, effectiveRemote, effectiveRemoteMeta);

            WorkingAccount account = MergeAccount(
                effectiveLocal,
                effectiveLocalMeta,
                effectiveRemote,
                effectiveRemoteMeta,
                createdAt,
                effectiveDeletion,
                localEntry,
                rejectedRemote);

            var killedHalves =
                (tombstone?.DeletedCiRoleHalves ?? ImmutableDictionary<CiRoleHalfKey, FieldStamp>.Empty).ToBuilder();

            if (!localAlive && localEntry is not null)
            {
                CollectDeletedRoleHalves(killedHalves, localEntry, localMeta, effectiveDeletion, now);
            }

            if (!remoteAlive && remoteEntry is not null)
            {
                CollectDeletedRoleHalves(killedHalves, remoteEntry, remoteMeta, effectiveDeletion, now);
            }

            if (killedHalves.Count > 0)
            {
                ApplyTombstoneDeletedRoleHalves(account, killedHalves.ToImmutable());
            }

            working.Add(account);
        }

        EnforceCiRoleHalfExclusivity(working, mergedTombstones);
        SettleCiRolesAndTokenDates(working);
        EnforceStandaloneCiTokenExclusivity(working);

        Roster mergedRoster = new(working.Select(static item => item.Entry));
        ImmutableDictionary<AccountEmail, RosterEntrySyncMetadata>.Builder mergedEntriesMeta =
            ImmutableDictionary.CreateBuilder<AccountEmail, RosterEntrySyncMetadata>();
        foreach (WorkingAccount item in working)
        {
            mergedEntriesMeta[item.Entry.Email] = item.Metadata;
        }

        RosterSyncMetadata mergedMeta = new RosterSyncMetadata(
            mergedEntriesMeta.ToImmutable(),
            mergedTombstones.ToImmutableDictionary()).PruneExpiredTombstones(now);

        bool changed = !local.Roster.Entries.SequenceEqual(mergedRoster.Entries) || !local.Metadata.Equals(mergedMeta);
        return new RosterMergeResult(new RosterSnapshot(mergedRoster, mergedMeta), changed);
    }

    private static RosterEntrySyncMetadata StampNewEntry(
        RosterEntry entry,
        FieldStamp stamp,
        FieldStamp deletedBefore,
        AccountTombstone? priorTombstone)
    {
        ImmutableDictionary<CiRoleHalfKey, CiRoleHalfStamp>.Builder halves =
            ImmutableDictionary.CreateBuilder<CiRoleHalfKey, CiRoleHalfStamp>();
        if (priorTombstone is not null && stamp > priorTombstone.Deleted)
        {
            foreach ((CiRoleHalfKey key, FieldStamp deletedStamp) in priorTombstone.DeletedCiRoleHalves)
            {
                halves[key] = new CiRoleHalfStamp(deletedStamp, IsDeleted: true);
            }
        }

        foreach ((CiRoleHalfKey key, _) in ExtractHalves(entry))
        {
            halves[key] = new CiRoleHalfStamp(stamp, IsDeleted: false);
        }

        return new RosterEntrySyncMetadata(
            CreatedAt: stamp,
            Alias: entry.Alias is not null ? stamp : FieldStamp.Zero,
            Paused: entry.Paused ? stamp : FieldStamp.Zero,
            Notes: entry.Notes is not null ? stamp : FieldStamp.Zero,
            CiTokenGeneratedOn: !entry.HasTokenHalf && entry.CiTokenGeneratedOn is not null ? stamp : FieldStamp.Zero,
            CostSettingsConfirmedOn: entry.CostSettingsConfirmedOn is not null ? stamp : FieldStamp.Zero,
            ApiCreditResetDay: entry.ApiCreditResetDay is not null ? stamp : FieldStamp.Zero,
            ApiCreditExhaustedAt: entry.ApiCreditExhaustedAt is not null ? stamp : FieldStamp.Zero,
            CiRoleHalves: halves.ToImmutable())
        {
            DeletedBefore = deletedBefore,
        };
    }

    private static RosterEntrySyncMetadata StampEditedEntry(
        RosterEntry before,
        RosterEntrySyncMetadata beforeMeta,
        RosterEntry after,
        FieldStamp stamp)
    {
        Dictionary<CiRoleHalfKey, HalfValue> beforeHalves = ExtractHalves(before);
        Dictionary<CiRoleHalfKey, HalfValue> afterHalves = ExtractHalves(after);
        var halfStamps = beforeMeta.CiRoleHalves.ToBuilder();

        foreach ((CiRoleHalfKey key, HalfValue afterValue) in afterHalves)
        {
            if (!beforeHalves.TryGetValue(key, out HalfValue beforeValue) || beforeValue != afterValue)
            {
                halfStamps[key] = new CiRoleHalfStamp(stamp, IsDeleted: false);
            }
        }

        foreach (CiRoleHalfKey key in beforeHalves.Keys.Where(key => !afterHalves.ContainsKey(key)))
        {
            halfStamps[key] = new CiRoleHalfStamp(stamp, IsDeleted: true);
        }

        FieldStamp ciTokenStamp = beforeMeta.CiTokenGeneratedOn;
        if (!after.HasTokenHalf)
        {
            bool standaloneDateSet = before.HasTokenHalf
                ? after.CiTokenGeneratedOn is not null
                : before.CiTokenGeneratedOn != after.CiTokenGeneratedOn;
            if (standaloneDateSet)
            {
                ciTokenStamp = stamp;
            }
        }

        return new RosterEntrySyncMetadata(
            CreatedAt: beforeMeta.CreatedAt,
            Alias: string.Equals(before.Alias, after.Alias, StringComparison.Ordinal) ? beforeMeta.Alias : stamp,
            Paused: before.Paused == after.Paused ? beforeMeta.Paused : stamp,
            Notes: string.Equals(before.Notes, after.Notes, StringComparison.Ordinal) ? beforeMeta.Notes : stamp,
            CiTokenGeneratedOn: ciTokenStamp,
            CostSettingsConfirmedOn: before.CostSettingsConfirmedOn == after.CostSettingsConfirmedOn ? beforeMeta.CostSettingsConfirmedOn : stamp,
            ApiCreditResetDay: before.ApiCreditResetDay == after.ApiCreditResetDay ? beforeMeta.ApiCreditResetDay : stamp,
            ApiCreditExhaustedAt: before.ApiCreditExhaustedAt == after.ApiCreditExhaustedAt ? beforeMeta.ApiCreditExhaustedAt : stamp,
            CiRoleHalves: halfStamps.ToImmutable())
        {
            DeletedBefore = beforeMeta.DeletedBefore,
        };
    }

    private static Dictionary<AccountEmail, AccountTombstone> MergeActiveTombstones(
        ImmutableDictionary<AccountEmail, AccountTombstone> local,
        ImmutableDictionary<AccountEmail, AccountTombstone> remote,
        DateTimeOffset now)
    {
        Dictionary<AccountEmail, AccountTombstone> merged = [];
        foreach (AccountTombstone candidate in local.Values.Concat(remote.Values))
        {
            if (!RosterSyncMetadata.IsRetained(candidate.Deleted, now))
            {
                continue;
            }

            AccountTombstone tombstone = candidate.WithRoleHalvesWhere(stamp => RosterSyncMetadata.IsRetained(stamp, now));
            if (!merged.TryGetValue(tombstone.Email, out AccountTombstone? existing))
            {
                merged[tombstone.Email] = tombstone;
                continue;
            }

            FieldStamp winningDeleted = MaxStamp(existing.Deleted, tombstone.Deleted);
            var combinedHalves = existing.DeletedCiRoleHalves.ToBuilder();
            foreach ((CiRoleHalfKey key, FieldStamp halfStamp) in tombstone.DeletedCiRoleHalves)
            {
                KeepNewest(combinedHalves, key, halfStamp);
            }

            merged[tombstone.Email] = new AccountTombstone(tombstone.Email, winningDeleted, combinedHalves.ToImmutable());
        }

        return merged;
    }

    private static AccountTombstone FoldDeletedRoleHalves(
        AccountTombstone tombstone,
        FieldStamp effectiveDeletion,
        RosterEntry? localEntry,
        RosterEntrySyncMetadata localMeta,
        RosterEntry? remoteEntry,
        RosterEntrySyncMetadata remoteMeta,
        DateTimeOffset now)
    {
        var deletedHalves = tombstone.DeletedCiRoleHalves.ToBuilder();
        CollectDeletedRoleHalves(deletedHalves, localEntry, localMeta, effectiveDeletion, now);
        CollectDeletedRoleHalves(deletedHalves, remoteEntry, remoteMeta, effectiveDeletion, now);
        return tombstone with { DeletedCiRoleHalves = deletedHalves.ToImmutable() };
    }

    private static void CollectDeletedRoleHalves(
        ImmutableDictionary<CiRoleHalfKey, FieldStamp>.Builder target,
        RosterEntry? entry,
        RosterEntrySyncMetadata meta,
        FieldStamp effectiveDeletion,
        DateTimeOffset now)
    {
        if (entry is not null)
        {
            foreach (CiRoleHalfKey key in ExtractHalves(entry).Keys)
            {
                FieldStamp deletedStamp = MaxStamp(LiveStamp(meta.CiRoleHalves, key), effectiveDeletion);
                if (RosterSyncMetadata.IsRetained(deletedStamp, now))
                {
                    KeepNewest(target, key, deletedStamp);
                }
            }
        }

        foreach ((CiRoleHalfKey key, CiRoleHalfStamp halfStamp) in meta.CiRoleHalves)
        {
            FieldStamp deletedStamp = halfStamp.IsDeleted
                ? halfStamp.Stamp
                : MaxStamp(halfStamp.Stamp, effectiveDeletion);
            if (!deletedStamp.IsZero && RosterSyncMetadata.IsRetained(deletedStamp, now))
            {
                KeepNewest(target, key, deletedStamp);
            }
        }
    }

    private static void ApplyTombstoneDeletedRoleHalves(
        WorkingAccount account,
        ImmutableDictionary<CiRoleHalfKey, FieldStamp> deletedHalves)
    {
        var halfStamps = account.Metadata.CiRoleHalves.ToBuilder();
        bool changed = false;
        foreach ((CiRoleHalfKey key, FieldStamp deletedStamp) in deletedHalves)
        {
            if (halfStamps.TryGetValue(key, out CiRoleHalfStamp existing) && existing.Stamp >= deletedStamp)
            {
                continue;
            }

            account.ActiveHalves.Remove(key);
            halfStamps[key] = new CiRoleHalfStamp(deletedStamp, IsDeleted: true);
            changed = true;
        }

        if (changed)
        {
            account.Metadata = account.Metadata with { CiRoleHalves = halfStamps.ToImmutable() };
        }
    }

    private static WorkingAccount MergeAccount(
        RosterEntry? localEntry,
        RosterEntrySyncMetadata localMeta,
        RosterEntry? remoteEntry,
        RosterEntrySyncMetadata remoteMeta,
        FieldStamp createdAt,
        FieldStamp deletedBefore,
        RosterEntry? machineLocalSource,
        RejectedRemoteFields rejectedRemote)
    {
        if (localEntry is not null && remoteEntry is null)
        {
            return new WorkingAccount(
                localEntry,
                localMeta with { CreatedAt = createdAt, DeletedBefore = deletedBefore },
                ExtractHalves(localEntry));
        }

        if (localEntry is null && remoteEntry is not null)
        {
            RosterEntry sanitized = WithMachineLocalFieldsFrom(remoteEntry, machineLocalSource);
            return new WorkingAccount(
                sanitized,
                remoteMeta with { CreatedAt = createdAt, DeletedBefore = deletedBefore },
                ExtractHalves(sanitized));
        }

        RosterEntry local = localEntry!;
        RosterEntry remote = remoteEntry!;

        (string? alias, FieldStamp aliasStamp) = rejectedRemote.HasFlag(RejectedRemoteFields.Alias)
            ? (local.Alias, localMeta.Alias)
            : MergeString(local.Alias, localMeta.Alias, remote.Alias, remoteMeta.Alias);
        (bool paused, FieldStamp pausedStamp) = rejectedRemote.HasFlag(RejectedRemoteFields.Paused)
            ? (local.Paused, localMeta.Paused)
            : MergeBool(local.Paused, localMeta.Paused, remote.Paused, remoteMeta.Paused);
        (string? notes, FieldStamp notesStamp) = rejectedRemote.HasFlag(RejectedRemoteFields.Notes)
            ? (local.Notes, localMeta.Notes)
            : MergeString(local.Notes, localMeta.Notes, remote.Notes, remoteMeta.Notes);
        DateOnly? localStandalone = local.HasTokenHalf ? null : local.CiTokenGeneratedOn;
        DateOnly? remoteStandalone = remote.HasTokenHalf ? null : remote.CiTokenGeneratedOn;
        (DateOnly? standaloneToken, FieldStamp standaloneTokenStamp) = rejectedRemote.HasFlag(RejectedRemoteFields.CiTokenGeneratedOn)
            ? (localStandalone, localMeta.CiTokenGeneratedOn)
            : MergeNullable(localStandalone, localMeta.CiTokenGeneratedOn, remoteStandalone, remoteMeta.CiTokenGeneratedOn);
        (DateOnly? costConfirmed, FieldStamp costConfirmedStamp) = rejectedRemote.HasFlag(RejectedRemoteFields.CostSettingsConfirmedOn)
            ? (local.CostSettingsConfirmedOn, localMeta.CostSettingsConfirmedOn)
            : MergeNullable(
                local.CostSettingsConfirmedOn,
                localMeta.CostSettingsConfirmedOn,
                remote.CostSettingsConfirmedOn,
                remoteMeta.CostSettingsConfirmedOn);
        (int? resetDay, FieldStamp resetDayStamp) = rejectedRemote.HasFlag(RejectedRemoteFields.ApiCreditResetDay)
            ? (local.ApiCreditResetDay, localMeta.ApiCreditResetDay)
            : MergeNullable(
                local.ApiCreditResetDay,
                localMeta.ApiCreditResetDay,
                remote.ApiCreditResetDay,
                remoteMeta.ApiCreditResetDay);
        (DateTimeOffset? exhaustedAt, FieldStamp exhaustedStamp) = rejectedRemote.HasFlag(RejectedRemoteFields.ApiCreditExhaustedAt)
            ? (local.ApiCreditExhaustedAt, localMeta.ApiCreditExhaustedAt)
            : MergeNullable(
                local.ApiCreditExhaustedAt,
                localMeta.ApiCreditExhaustedAt,
                remote.ApiCreditExhaustedAt,
                remoteMeta.ApiCreditExhaustedAt);

        (Dictionary<CiRoleHalfKey, HalfValue> activeHalves, ImmutableDictionary<CiRoleHalfKey, CiRoleHalfStamp> halfStamps) =
            MergeCiRoleHalves(local, localMeta, remote, remoteMeta);

        RosterEntry mergedEntry = local with
        {
            Alias = alias,
            Paused = paused,
            Notes = notes,
            CiTokenGeneratedOn = standaloneToken,
            CostSettingsConfirmedOn = costConfirmed,
            ApiCreditResetDay = resetDay,
            ApiCreditExhaustedAt = exhaustedAt,
        };

        RosterEntrySyncMetadata mergedMeta = new(
            createdAt,
            aliasStamp,
            pausedStamp,
            notesStamp,
            standaloneTokenStamp,
            costConfirmedStamp,
            resetDayStamp,
            exhaustedStamp,
            halfStamps)
        {
            DeletedBefore = deletedBefore,
        };

        return new WorkingAccount(mergedEntry, mergedMeta, activeHalves);
    }

    private static RosterEntry WithMachineLocalFieldsFrom(RosterEntry entry, RosterEntry? source) =>
        entry with
        {
            Browser = source?.Browser,
            BrowserProfileDirectory = source?.BrowserProfileDirectory,
            ConsoleApiKeySetOn = source?.ConsoleApiKeySetOn,
            AdminKeySetOn = source?.AdminKeySetOn,
            CiTokenStoredOn = source?.CiTokenStoredOn,
        };

    private static (Dictionary<CiRoleHalfKey, HalfValue> Active, ImmutableDictionary<CiRoleHalfKey, CiRoleHalfStamp> Stamps)
        MergeCiRoleHalves(
            RosterEntry local,
            RosterEntrySyncMetadata localMeta,
            RosterEntry remote,
            RosterEntrySyncMetadata remoteMeta)
    {
        Dictionary<CiRoleHalfKey, HalfValue> localHalves = ExtractHalves(local);
        Dictionary<CiRoleHalfKey, HalfValue> remoteHalves = ExtractHalves(remote);

        HashSet<CiRoleHalfKey> allKeys =
        [
            .. localHalves.Keys,
            .. localMeta.CiRoleHalves.Keys,
            .. remoteHalves.Keys,
            .. remoteMeta.CiRoleHalves.Keys,
        ];

        Dictionary<CiRoleHalfKey, HalfValue> active = [];
        ImmutableDictionary<CiRoleHalfKey, CiRoleHalfStamp>.Builder stamps =
            ImmutableDictionary.CreateBuilder<CiRoleHalfKey, CiRoleHalfStamp>();

        foreach (CiRoleHalfKey key in allKeys)
        {
            HalfCandidate? localCandidate = BuildHalfCandidate(key, localHalves, localMeta.CiRoleHalves);
            HalfCandidate? remoteCandidate = BuildHalfCandidate(key, remoteHalves, remoteMeta.CiRoleHalves);
            if (PickHalfWinner(localCandidate, remoteCandidate) is not HalfCandidate winner)
            {
                continue;
            }

            if (winner.Value is not HalfValue value)
            {
                stamps[key] = new CiRoleHalfStamp(winner.Stamp, IsDeleted: true);
                continue;
            }

            active[key] = value;
            if (!winner.Stamp.IsZero || localMeta.CiRoleHalves.ContainsKey(key) || remoteMeta.CiRoleHalves.ContainsKey(key))
            {
                stamps[key] = new CiRoleHalfStamp(winner.Stamp, IsDeleted: false);
            }
        }

        return (active, stamps.ToImmutable());
    }

    private static HalfCandidate? BuildHalfCandidate(
        CiRoleHalfKey key,
        Dictionary<CiRoleHalfKey, HalfValue> activeHalves,
        ImmutableDictionary<CiRoleHalfKey, CiRoleHalfStamp> stamps)
    {
        if (activeHalves.TryGetValue(key, out HalfValue activeValue))
        {
            return new HalfCandidate(LiveStamp(stamps, key), activeValue);
        }

        return stamps.TryGetValue(key, out CiRoleHalfStamp stampRecord) && stampRecord.IsDeleted
            ? new HalfCandidate(stampRecord.Stamp, Value: null)
            : null;
    }

    private static HalfCandidate? PickHalfWinner(HalfCandidate? localCandidate, HalfCandidate? remoteCandidate)
    {
        if (localCandidate is not HalfCandidate local)
        {
            return remoteCandidate;
        }

        if (remoteCandidate is not HalfCandidate remote)
        {
            return local;
        }

        int compare = remote.Stamp.CompareTo(local.Stamp);
        if (compare > 0)
        {
            return remote;
        }

        if (compare < 0)
        {
            return local;
        }

        if (local.IsDeleted != remote.IsDeleted)
        {
            return local.IsDeleted ? local : remote;
        }

        if (local.Value is HalfValue lv && remote.Value is HalfValue rv)
        {
            int dateCompare = rv.SetOn.CompareTo(lv.SetOn);
            if (dateCompare != 0)
            {
                return dateCompare > 0 ? remote : local;
            }

            return Nullable.Compare(rv.SetAt, lv.SetAt) > 0 ? remote : local;
        }

        return local;
    }

    private static void EnforceCiRoleHalfExclusivity(
        List<WorkingAccount> accounts,
        Dictionary<AccountEmail, AccountTombstone> tombstones)
    {
        Dictionary<CiRoleHalfKey, List<RoleHalfRecord>> recordsByHalf = [];
        foreach (WorkingAccount account in accounts)
        {
            HashSet<CiRoleHalfKey> keys = [.. account.ActiveHalves.Keys, .. account.Metadata.CiRoleHalves.Keys];
            foreach (CiRoleHalfKey key in keys)
            {
                if (BuildHalfCandidate(key, account.ActiveHalves, account.Metadata.CiRoleHalves) is HalfCandidate held)
                {
                    AddRoleHalfRecord(recordsByHalf, key, new RoleHalfRecord(account, account.Entry.Email, held.Stamp, held.Value));
                }
            }
        }

        foreach (AccountTombstone tombstone in tombstones.Values)
        {
            foreach ((CiRoleHalfKey key, FieldStamp deletedStamp) in tombstone.DeletedCiRoleHalves)
            {
                AddRoleHalfRecord(recordsByHalf, key, new RoleHalfRecord(Account: null, tombstone.Email, deletedStamp, Value: null));
            }
        }

        foreach ((CiRoleHalfKey key, List<RoleHalfRecord> records) in recordsByHalf)
        {
            if (records.Count <= 1 || !records.Any(static record => record.IsActive))
            {
                continue;
            }

            RoleHalfRecord winner = records
                .OrderByDescending(static record => record.Stamp)
                .ThenByDescending(static record => record.IsActive)
                .ThenByDescending(static record => record.Value?.SetOn)
                .ThenByDescending(static record => record.Value?.SetAt)
                .ThenByDescending(static record => record.Email.Value, StringComparer.Ordinal)
                .First();

            foreach (RoleHalfRecord record in records)
            {
                if (!record.IsActive || record.Account is null || ReferenceEquals(record.Account, winner.Account))
                {
                    continue;
                }

                record.Account.ActiveHalves.Remove(key);
                record.Account.Metadata = record.Account.Metadata with
                {
                    CiRoleHalves = record.Account.Metadata.CiRoleHalves.SetItem(key, new CiRoleHalfStamp(record.Stamp, IsDeleted: true)),
                };
            }
        }
    }

    private static void AddRoleHalfRecord(
        Dictionary<CiRoleHalfKey, List<RoleHalfRecord>> recordsByHalf,
        CiRoleHalfKey key,
        RoleHalfRecord record)
    {
        if (!recordsByHalf.TryGetValue(key, out List<RoleHalfRecord>? list))
        {
            list = [];
            recordsByHalf[key] = list;
        }

        list.Add(record);
    }

    private static void SettleCiRolesAndTokenDates(List<WorkingAccount> accounts)
    {
        foreach (WorkingAccount account in accounts)
        {
            Dictionary<CiRole, CiRoleAssignment> byRole = [];
            foreach ((CiRoleHalfKey key, HalfValue value) in account.ActiveHalves)
            {
                CiRoleAssignment existing = byRole.GetValueOrDefault(key.Role) ?? new CiRoleAssignment(key.Role);
                byRole[key.Role] = key.Half == CiRoleHalf.Token
                    ? existing with { TokenSetOn = value.SetOn, TokenSetAt = value.SetAt }
                    : existing with { KeySetOn = value.SetOn, KeySetAt = value.SetAt };
            }

            ImmutableArray<CiRoleAssignment> sortedRoles =
            [
                .. byRole.Values
                    .OrderBy(static assignment => assignment.Role.Owner, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(static assignment => assignment.Role.Scope)
                    .ThenBy(static assignment => assignment.Role.Prefix, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(static assignment => assignment.Role.TokenSecretOverride ?? string.Empty, StringComparer.OrdinalIgnoreCase),
            ];

            DateOnly? maxTokenDate = sortedRoles.Max(static assignment => assignment.TokenSetOn);
            FieldStamp? newestTokenTombstone = null;
            foreach ((CiRoleHalfKey key, CiRoleHalfStamp halfStamp) in account.Metadata.CiRoleHalves)
            {
                if (key.Half == CiRoleHalf.Token && halfStamp.IsDeleted)
                {
                    newestTokenTombstone = MaxStamp(newestTokenTombstone ?? halfStamp.Stamp, halfStamp.Stamp);
                }
            }

            DateOnly? settledTokenDate;
            if (maxTokenDate is not null)
            {
                settledTokenDate = maxTokenDate;
            }
            else if (newestTokenTombstone is FieldStamp newest && account.Metadata.CiTokenGeneratedOn <= newest)
            {
                settledTokenDate = null;
            }
            else
            {
                settledTokenDate = account.Entry.CiTokenGeneratedOn;
            }

            account.Entry = account.Entry with
            {
                CiRoles = sortedRoles,
                CiTokenGeneratedOn = settledTokenDate,
            };
        }
    }

    private static void EnforceStandaloneCiTokenExclusivity(List<WorkingAccount> accounts)
    {
        List<WorkingAccount> standaloneRecords =
        [
            .. accounts.Where(static a =>
                a.Entry.CiRoles.IsEmpty
                && (a.Entry.CiTokenGeneratedOn is not null || !a.Metadata.CiTokenGeneratedOn.IsZero)),
        ];
        if (standaloneRecords.Count <= 1 || !standaloneRecords.Any(static a => a.Entry.CiTokenGeneratedOn is not null))
        {
            return;
        }

        WorkingAccount winner = standaloneRecords
            .OrderByDescending(static a => a.Metadata.CiTokenGeneratedOn)
            .ThenByDescending(static a => a.Entry.CiTokenGeneratedOn is not null)
            .ThenByDescending(static a => a.Entry.CiTokenGeneratedOn)
            .ThenByDescending(static a => a.Entry.Email.Value, StringComparer.Ordinal)
            .First();

        foreach (WorkingAccount account in standaloneRecords)
        {
            if (account.Entry.CiTokenGeneratedOn is null || ReferenceEquals(account, winner))
            {
                continue;
            }

            account.Entry = account.Entry with { CiTokenGeneratedOn = null };
        }
    }

    private static Dictionary<CiRoleHalfKey, HalfValue> ExtractHalves(RosterEntry entry)
    {
        Dictionary<CiRoleHalfKey, HalfValue> halves = [];
        foreach (CiRoleAssignment assignment in entry.CiRoles)
        {
            if (assignment.TokenSetOn is DateOnly tokenOn)
            {
                halves[new CiRoleHalfKey(assignment.Role, CiRoleHalf.Token)] = new HalfValue(tokenOn, assignment.TokenSetAt);
            }

            if (assignment.Role.HasKeyHalf && assignment.KeySetOn is DateOnly keyOn)
            {
                halves[new CiRoleHalfKey(assignment.Role, CiRoleHalf.Key)] = new HalfValue(keyOn, assignment.KeySetAt);
            }
        }

        return halves;
    }

    private readonly record struct HalfValue(DateOnly SetOn, DateTimeOffset? SetAt);

    private readonly record struct HalfCandidate(FieldStamp Stamp, HalfValue? Value)
    {
        public bool IsDeleted => Value is null;
    }

    private readonly record struct RoleHalfRecord(
        WorkingAccount? Account,
        AccountEmail Email,
        FieldStamp Stamp,
        HalfValue? Value)
    {
        public bool IsActive => Value is not null;
    }

    private sealed class WorkingAccount(
        RosterEntry entry,
        RosterEntrySyncMetadata metadata,
        Dictionary<CiRoleHalfKey, HalfValue> activeHalves)
    {
        public RosterEntry Entry { get; set; } = entry;

        public RosterEntrySyncMetadata Metadata { get; set; } = metadata;

        public Dictionary<CiRoleHalfKey, HalfValue> ActiveHalves { get; } = activeHalves;
    }
}
