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
            beforeMeta.Tombstones.TryGetValue(updated.Email, out AccountTombstone? priorTombstone);
            tombstones.Remove(updated.Email);

            if (previous is null)
            {
                FieldStamp deletedBefore = priorTombstone is not null && stamp > priorTombstone.Deleted
                    ? priorTombstone.Deleted
                    : FieldStamp.Zero;
                entries[updated.Email] = StampNewEntry(updated, stamp, deletedBefore);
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
                continue;
            }

            mergedTombstones.Remove(email);

            RosterEntry? effectiveLocal = localAlive ? localEntry : null;
            RosterEntrySyncMetadata effectiveLocalMeta = localAlive ? localMeta : RosterEntrySyncMetadata.Empty;
            RosterEntry? effectiveRemote = remoteAlive ? remoteEntry : null;
            RosterEntrySyncMetadata effectiveRemoteMeta = remoteAlive ? remoteMeta : RosterEntrySyncMetadata.Empty;
            FieldStamp createdAt = ResolveCreatedAt(effectiveLocal, effectiveLocalMeta, effectiveRemote, effectiveRemoteMeta);

            working.Add(MergeAccount(
                effectiveLocal,
                effectiveLocalMeta,
                effectiveRemote,
                effectiveRemoteMeta,
                createdAt,
                effectiveDeletion,
                localEntry));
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

    private static RosterEntrySyncMetadata StampNewEntry(RosterEntry entry, FieldStamp stamp, FieldStamp deletedBefore)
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
            bool becameExplicitStandalone = after.CiTokenGeneratedOn is not null
                && (before.CiTokenGeneratedOn != after.CiTokenGeneratedOn || before.HasTokenHalf);
            bool editedStandalone = !before.HasTokenHalf && before.CiTokenGeneratedOn != after.CiTokenGeneratedOn;
            if (becameExplicitStandalone || editedStandalone)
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
        FieldStamp createdAt,
        FieldStamp deletedBefore,
        RosterEntry? machineLocalSource)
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
            RosterEntry sanitized = StripMachineLocalFields(remoteEntry);
            if (machineLocalSource is not null)
            {
                sanitized = sanitized with
                {
                    Browser = machineLocalSource.Browser,
                    BrowserProfileDirectory = machineLocalSource.BrowserProfileDirectory,
                    ConsoleApiKeySetOn = machineLocalSource.ConsoleApiKeySetOn,
                    AdminKeySetOn = machineLocalSource.AdminKeySetOn,
                    CiTokenStoredOn = machineLocalSource.CiTokenStoredOn,
                };
            }

            return new WorkingAccount(
                sanitized,
                remoteMeta with { CreatedAt = createdAt, DeletedBefore = deletedBefore },
                ExtractHalves(sanitized));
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
            halfStamps)
        {
            DeletedBefore = deletedBefore,
        };

        return new WorkingAccount(mergedEntry, mergedMeta, activeHalves);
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
        Dictionary<CiRoleHalfKey, List<RoleHalfRecord>> recordsByHalf = [];
        foreach (WorkingAccount account in accounts)
        {
            HashSet<CiRoleHalfKey> keys = [.. account.ActiveHalves.Keys, .. account.Metadata.CiRoleHalves.Keys];
            foreach (CiRoleHalfKey key in keys)
            {
                if (account.ActiveHalves.TryGetValue(key, out HalfValue activeValue))
                {
                    FieldStamp stamp = account.Metadata.CiRoleHalves.TryGetValue(key, out CiRoleHalfStamp halfStamp) && !halfStamp.IsDeleted
                        ? halfStamp.Stamp
                        : FieldStamp.Zero;
                    AddRoleHalfRecord(recordsByHalf, key, new RoleHalfRecord(account, stamp, IsActive: true, activeValue));
                }
                else if (account.Metadata.CiRoleHalves.TryGetValue(key, out CiRoleHalfStamp deletedStamp) && deletedStamp.IsDeleted)
                {
                    AddRoleHalfRecord(recordsByHalf, key, new RoleHalfRecord(account, deletedStamp.Stamp, IsActive: false, Value: null));
                }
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
                .ThenByDescending(static record => record.Account.Entry.Email.Value, StringComparer.Ordinal)
                .First();

            foreach (RoleHalfRecord record in records)
            {
                if (!record.IsActive || (winner.IsActive && ReferenceEquals(record.Account, winner.Account)))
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
                    .Where(static assignment => assignment.HasToken || assignment.HasKey)
                    .OrderBy(static assignment => assignment.Role.Owner, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(static assignment => assignment.Role.Scope)
                    .ThenBy(static assignment => assignment.Role.Prefix, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(static assignment => assignment.Role.TokenSecretOverride ?? string.Empty, StringComparer.OrdinalIgnoreCase),
            ];

            DateOnly? maxTokenDate = sortedRoles.Max(static assignment => assignment.TokenSetOn);
            FieldStamp newestTokenTombstone = account.Metadata.CiRoleHalves
                .Where(static kv => kv.Key.Half == CiRoleHalf.Token && kv.Value.IsDeleted)
                .Select(static kv => kv.Value.Stamp)
                .DefaultIfEmpty(FieldStamp.Zero)
                .Max();
            DateOnly? settledTokenDate;
            if (maxTokenDate is not null)
            {
                settledTokenDate = maxTokenDate;
            }
            else if (!newestTokenTombstone.IsZero && account.Metadata.CiTokenGeneratedOn <= newestTokenTombstone)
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
        bool winnerIsActive = winner.Entry.CiTokenGeneratedOn is not null;

        foreach (WorkingAccount account in standaloneRecords)
        {
            if (account.Entry.CiTokenGeneratedOn is null || (winnerIsActive && ReferenceEquals(account, winner)))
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

    private static bool RostersEqual(Roster left, Roster right) =>
        left.Entries.Count == right.Entries.Count
        && left.Entries.SequenceEqual(right.Entries);

    private readonly record struct HalfValue(DateOnly SetOn, DateTimeOffset? SetAt);

    private readonly record struct HalfCandidate(
        bool HasRecord,
        bool IsDeleted,
        FieldStamp Stamp,
        HalfValue? Value);

    private readonly record struct RoleHalfRecord(
        WorkingAccount Account,
        FieldStamp Stamp,
        bool IsActive,
        HalfValue? Value);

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
