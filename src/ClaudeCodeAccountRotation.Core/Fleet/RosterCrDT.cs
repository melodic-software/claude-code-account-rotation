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
public static class RosterCrDT
{
    /// <summary>Clears all strictly machine-local fields before sharing an entry with remote peers.</summary>
    public static RosterEntry StripMachineLocalFields(RosterEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry with
        {
            Browser = null,
            BrowserProfileDirectory = null,
            ConsoleApiKeySetOn = null,
            AdminKeySetOn = null,
            CiTokenStoredOn = null,
        };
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
            tombstones.Remove(updated.Email);

            if (previous is null)
            {
                entries[updated.Email] = StampNewEntry(updated, stamp);
            }
            else
            {
                RosterEntrySyncMetadata prevMeta = beforeMeta.MetadataFor(updated.Email);
                entries[updated.Email] = StampEditedEntry(previous, prevMeta, updated, stamp);
            }
        }

        foreach (AccountEmail removedEmail in before.Entries
            .Where(entry => after.Find(entry.Email) is null)
            .Select(static removed => removed.Email))
        {
            entries.Remove(removedEmail);
            tombstones[removedEmail] = new AccountTombstone(removedEmail, stamp);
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

        Dictionary<AccountEmail, AccountTombstone> mergedTombstones = MergeActiveTombstones(
            local.Metadata.Tombstones,
            remote.Metadata.Tombstones,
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
            RosterEntry? remoteEntry = remote.Roster.Find(email);
            RosterEntrySyncMetadata localMeta = local.Metadata.MetadataFor(email);
            RosterEntrySyncMetadata remoteMeta = remote.Metadata.MetadataFor(email);

            FieldStamp createdAt = ResolveCreatedAt(localEntry, localMeta, remoteEntry, remoteMeta);

            if (mergedTombstones.TryGetValue(email, out AccountTombstone? tombstone))
            {
                if (createdAt > tombstone.Deleted)
                {
                    mergedTombstones.Remove(email);
                }
                else
                {
                    continue;
                }
            }

            working.Add(MergeAccount(localEntry, localMeta, remoteEntry, remoteMeta, createdAt));
        }

        EnforceCiRoleHalfExclusivity(working);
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

        bool changed = !RostersEqual(local.Roster, mergedRoster) || !local.Metadata.Equals(mergedMeta);
        return new RosterMergeResult(new RosterSnapshot(mergedRoster, mergedMeta), changed);
    }

    private static RosterEntrySyncMetadata StampNewEntry(RosterEntry entry, FieldStamp stamp)
    {
        ImmutableDictionary<CiRoleHalfKey, CiRoleHalfStamp>.Builder halves =
            ImmutableDictionary.CreateBuilder<CiRoleHalfKey, CiRoleHalfStamp>();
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
            CiRoleHalves: halves.ToImmutable());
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
        if (!after.HasTokenHalf && (before.CiTokenGeneratedOn != after.CiTokenGeneratedOn || before.HasTokenHalf))
        {
            ciTokenStamp = stamp;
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
            CiRoleHalves: halfStamps.ToImmutable());
    }

    private static Dictionary<AccountEmail, AccountTombstone> MergeActiveTombstones(
        ImmutableDictionary<AccountEmail, AccountTombstone> local,
        ImmutableDictionary<AccountEmail, AccountTombstone> remote,
        DateTimeOffset now)
    {
        Dictionary<AccountEmail, AccountTombstone> merged = [];
        foreach (AccountTombstone tombstone in local.Values.Concat(remote.Values))
        {
            if (now - tombstone.DeletedAt > RosterSyncMetadata.TombstoneRetention)
            {
                continue;
            }

            if (!merged.TryGetValue(tombstone.Email, out AccountTombstone? existing) || tombstone.Deleted > existing.Deleted)
            {
                merged[tombstone.Email] = tombstone;
            }
        }

        return merged;
    }

    private static WorkingAccount MergeAccount(
        RosterEntry? localEntry,
        RosterEntrySyncMetadata localMeta,
        RosterEntry? remoteEntry,
        RosterEntrySyncMetadata remoteMeta,
        FieldStamp createdAt)
    {
        if (localEntry is not null && remoteEntry is null)
        {
            return new WorkingAccount(
                localEntry,
                localMeta with { CreatedAt = createdAt },
                ExtractHalves(localEntry),
                hadTokenHalf: localEntry.HasTokenHalf);
        }

        if (localEntry is null && remoteEntry is not null)
        {
            RosterEntry sanitized = StripMachineLocalFields(remoteEntry);
            return new WorkingAccount(
                sanitized,
                remoteMeta with { CreatedAt = createdAt },
                ExtractHalves(sanitized),
                hadTokenHalf: sanitized.HasTokenHalf);
        }

        RosterEntry local = localEntry!;
        RosterEntry remote = remoteEntry!;

        (string? alias, FieldStamp aliasStamp) = MergeString(local.Alias, localMeta.Alias, remote.Alias, remoteMeta.Alias);
        (bool paused, FieldStamp pausedStamp) = MergeBool(local.Paused, localMeta.Paused, remote.Paused, remoteMeta.Paused);
        (string? notes, FieldStamp notesStamp) = MergeString(local.Notes, localMeta.Notes, remote.Notes, remoteMeta.Notes);
        (DateOnly? standaloneToken, FieldStamp standaloneTokenStamp) = MergeDateOnly(
            local.HasTokenHalf ? null : local.CiTokenGeneratedOn,
            localMeta.CiTokenGeneratedOn,
            remote.HasTokenHalf ? null : remote.CiTokenGeneratedOn,
            remoteMeta.CiTokenGeneratedOn);
        (DateOnly? costConfirmed, FieldStamp costConfirmedStamp) = MergeDateOnly(
            local.CostSettingsConfirmedOn,
            localMeta.CostSettingsConfirmedOn,
            remote.CostSettingsConfirmedOn,
            remoteMeta.CostSettingsConfirmedOn);
        (int? resetDay, FieldStamp resetDayStamp) = MergeInt(
            local.ApiCreditResetDay,
            localMeta.ApiCreditResetDay,
            remote.ApiCreditResetDay,
            remoteMeta.ApiCreditResetDay);
        (DateTimeOffset? exhaustedAt, FieldStamp exhaustedStamp) = MergeInstant(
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
            halfStamps);

        return new WorkingAccount(
            mergedEntry,
            mergedMeta,
            activeHalves,
            hadTokenHalf: local.HasTokenHalf || remote.HasTokenHalf);
    }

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
            HalfCandidate localCandidate = BuildHalfCandidate(key, localHalves, localMeta.CiRoleHalves);
            HalfCandidate remoteCandidate = BuildHalfCandidate(key, remoteHalves, remoteMeta.CiRoleHalves);
            HalfCandidate winner = PickHalfWinner(localCandidate, remoteCandidate);

            if (winner.HasRecord)
            {
                if (winner.IsDeleted)
                {
                    stamps[key] = new CiRoleHalfStamp(winner.Stamp, IsDeleted: true);
                }
                else if (winner.Value is HalfValue value)
                {
                    active[key] = value;
                    if (!winner.Stamp.IsZero || localMeta.CiRoleHalves.ContainsKey(key) || remoteMeta.CiRoleHalves.ContainsKey(key))
                    {
                        stamps[key] = new CiRoleHalfStamp(winner.Stamp, IsDeleted: false);
                    }
                }
            }
        }

        return (active, stamps.ToImmutable());
    }

    private static HalfCandidate BuildHalfCandidate(
        CiRoleHalfKey key,
        Dictionary<CiRoleHalfKey, HalfValue> activeHalves,
        ImmutableDictionary<CiRoleHalfKey, CiRoleHalfStamp> stamps)
    {
        bool hasActive = activeHalves.TryGetValue(key, out HalfValue activeValue);
        bool hasStamp = stamps.TryGetValue(key, out CiRoleHalfStamp stampRecord);

        if (hasActive)
        {
            FieldStamp effectiveStamp = hasStamp && !stampRecord.IsDeleted ? stampRecord.Stamp : FieldStamp.Zero;
            return new HalfCandidate(HasRecord: true, IsDeleted: false, effectiveStamp, activeValue);
        }

        if (hasStamp && stampRecord.IsDeleted)
        {
            return new HalfCandidate(HasRecord: true, IsDeleted: true, stampRecord.Stamp, Value: null);
        }

        return new HalfCandidate(HasRecord: false, IsDeleted: false, FieldStamp.Zero, Value: null);
    }

    private static HalfCandidate PickHalfWinner(HalfCandidate local, HalfCandidate remote)
    {
        if (!local.HasRecord)
        {
            return remote;
        }

        if (!remote.HasRecord)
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

    private static void EnforceCiRoleHalfExclusivity(List<WorkingAccount> accounts)
    {
        Dictionary<CiRoleHalfKey, List<(WorkingAccount Account, FieldStamp Stamp)>> claimsByHalf = [];
        foreach (WorkingAccount account in accounts)
        {
            foreach (CiRoleHalfKey key in account.ActiveHalves.Keys)
            {
                FieldStamp stamp = account.Metadata.CiRoleHalves.TryGetValue(key, out CiRoleHalfStamp halfStamp) && !halfStamp.IsDeleted
                    ? halfStamp.Stamp
                    : FieldStamp.Zero;

                if (!claimsByHalf.TryGetValue(key, out List<(WorkingAccount, FieldStamp)>? claimants))
                {
                    claimants = [];
                    claimsByHalf[key] = claimants;
                }

                claimants.Add((account, stamp));
            }
        }

        foreach ((CiRoleHalfKey key, List<(WorkingAccount Account, FieldStamp Stamp)> claimants) in claimsByHalf)
        {
            if (claimants.Count <= 1)
            {
                continue;
            }

            (WorkingAccount winner, FieldStamp winnerStamp) = claimants
                .OrderByDescending(static c => c.Stamp)
                .ThenByDescending(c => c.Account.ActiveHalves[key].SetOn)
                .ThenByDescending(c => c.Account.ActiveHalves[key].SetAt)
                .ThenByDescending(static c => c.Account.Entry.Email.Value, StringComparer.Ordinal)
                .First();

            foreach ((WorkingAccount claimant, _) in claimants)
            {
                if (ReferenceEquals(claimant, winner))
                {
                    continue;
                }

                claimant.ActiveHalves.Remove(key);
                claimant.Metadata = claimant.Metadata with
                {
                    CiRoleHalves = claimant.Metadata.CiRoleHalves.SetItem(key, new CiRoleHalfStamp(winnerStamp, IsDeleted: true)),
                };
            }
        }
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
                    .Where(static assignment => assignment.HasToken || assignment.HasKey)
                    .OrderBy(static assignment => assignment.Role.Owner, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(static assignment => assignment.Role.Prefix, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(static assignment => assignment.Role.TokenSecretOverride ?? string.Empty, StringComparer.OrdinalIgnoreCase),
            ];

            DateOnly? maxTokenDate = sortedRoles.Max(static assignment => assignment.TokenSetOn);
            DateOnly? settledTokenDate;
            if (maxTokenDate is not null)
            {
                settledTokenDate = maxTokenDate;
            }
            else if (account.HadTokenHalf)
            {
                FieldStamp newestTokenTombstone = account.Metadata.CiRoleHalves
                    .Where(static kv => kv.Key.Half == CiRoleHalf.Token && kv.Value.IsDeleted)
                    .Select(static kv => kv.Value.Stamp)
                    .DefaultIfEmpty(FieldStamp.Zero)
                    .Max();
                settledTokenDate = account.Metadata.CiTokenGeneratedOn > newestTokenTombstone
                    ? account.Entry.CiTokenGeneratedOn
                    : null;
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
        List<WorkingAccount> standaloneHolders =
        [
            .. accounts.Where(static a => a.Entry.CiRoles.IsEmpty && a.Entry.CiTokenGeneratedOn is not null),
        ];
        if (standaloneHolders.Count <= 1)
        {
            return;
        }

        WorkingAccount winner = standaloneHolders
            .OrderByDescending(static a => a.Metadata.CiTokenGeneratedOn)
            .ThenByDescending(static a => a.Entry.CiTokenGeneratedOn)
            .ThenByDescending(static a => a.Entry.Email.Value, StringComparer.Ordinal)
            .First();
        FieldStamp winnerStamp = winner.Metadata.CiTokenGeneratedOn;

        foreach (WorkingAccount loser in standaloneHolders)
        {
            if (ReferenceEquals(loser, winner))
            {
                continue;
            }

            loser.Entry = loser.Entry with { CiTokenGeneratedOn = null };
            loser.Metadata = loser.Metadata with { CiTokenGeneratedOn = winnerStamp };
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

    private static bool RostersEqual(Roster left, Roster right) =>
        left.Entries.Count == right.Entries.Count
        && left.Entries.SequenceEqual(right.Entries);

    private readonly record struct HalfValue(DateOnly SetOn, DateTimeOffset? SetAt);

    private readonly record struct HalfCandidate(
        bool HasRecord,
        bool IsDeleted,
        FieldStamp Stamp,
        HalfValue? Value);

    private sealed class WorkingAccount(
        RosterEntry entry,
        RosterEntrySyncMetadata metadata,
        Dictionary<CiRoleHalfKey, HalfValue> activeHalves,
        bool hadTokenHalf)
    {
        public RosterEntry Entry { get; set; } = entry;

        public RosterEntrySyncMetadata Metadata { get; set; } = metadata;

        public Dictionary<CiRoleHalfKey, HalfValue> ActiveHalves { get; } = activeHalves;

        public bool HadTokenHalf { get; } = hadTokenHalf;
    }
}
