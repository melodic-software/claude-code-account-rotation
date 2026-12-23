using System.Collections.Immutable;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Tests.Fleet;

public sealed class RosterCrDTStampRuleTests
{
    private static readonly MachineId _desktop = MachineId.Parse("desktop-01").Value;
    private static readonly MachineId _laptop = MachineId.Parse("laptop-01").Value;
    private static readonly AccountEmail _alice = AccountEmail.Parse("alice@example.com").Value;
    private static readonly DateTimeOffset _now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly CiRole _role = new("AUTOMATIONS", CiSecretScope.Organization, "octo");
    private static readonly CiRoleHalfKey _tokenHalf = new(_role, CiRoleHalf.Token);
    private static readonly CiRoleHalfKey _keyHalf = new(_role, CiRoleHalf.Key);

    private static RosterEntrySyncMetadata AllFieldsStamped(FieldStamp createdAt, FieldStamp fields) =>
        new(createdAt, fields, fields, fields, fields, fields, fields, fields, ImmutableDictionary<CiRoleHalfKey, CiRoleHalfStamp>.Empty);

    private static RosterEntry Entry(DateOnly? date, int? resetDay, DateTimeOffset? exhaustedAt) =>
        new(_alice, CiTokenGeneratedOn: date)
        {
            CostSettingsConfirmedOn = date,
            ApiCreditResetDay = resetDay,
            ApiCreditExhaustedAt = exhaustedAt,
        };

    private static RosterSnapshot Snapshot(RosterEntry entry, RosterEntrySyncMetadata metadata) =>
        new(new Roster([entry]), RosterSyncMetadata.Empty with { Entries = RosterSyncMetadata.Empty.Entries.Add(entry.Email, metadata) });

    private static RosterSnapshot Deleted(AccountTombstone tombstone) =>
        new(Roster.Empty, RosterSyncMetadata.Empty with { Tombstones = RosterSyncMetadata.Empty.Tombstones.Add(tombstone.Email, tombstone) });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryFutureStampedRemoteFieldIsRejected(bool localIsStamped)
    {
        FieldStamp created = new(_now.AddDays(-2), _desktop);
        FieldStamp localStamp = localIsStamped ? new FieldStamp(_now.AddDays(-1), _desktop) : FieldStamp.Zero;
        RosterEntry localEntry = Entry(new DateOnly(2026, 11, 1), 5, _now.AddDays(-1)) with { Alias = "a", Notes = "a" };
        RosterEntry remoteEntry = Entry(new DateOnly(2026, 11, 30), 25, _now) with { Alias = "z", Notes = "z", Paused = true };
        RosterSnapshot local = Snapshot(localEntry, AllFieldsStamped(created, localStamp));
        RosterSnapshot remote = Snapshot(remoteEntry, AllFieldsStamped(created, new FieldStamp(_now.AddDays(1), _laptop)));

        RosterMergeResult result = RosterCrDT.Merge(local, remote, _now);

        result.Merged.Roster.Find(_alice).ShouldBe(localEntry);
        result.Merged.Metadata.ShouldBe(local.Metadata);
        result.Changed.ShouldBeFalse();
    }

    [Fact]
    public void EqualStampsKeepTheGreaterValueFromEitherSide()
    {
        FieldStamp stamp = new(_now.AddDays(-1), _desktop);
        RosterSnapshot lesser = Snapshot(Entry(new DateOnly(2026, 11, 1), 5, _now.AddDays(-2)), AllFieldsStamped(stamp, stamp));
        RosterEntry greaterEntry = Entry(new DateOnly(2026, 11, 2), 6, _now.AddDays(-1));
        RosterSnapshot greater = Snapshot(greaterEntry, AllFieldsStamped(stamp, stamp));

        RosterCrDT.Merge(lesser, greater, _now).Merged.Roster.Find(_alice).ShouldBe(greaterEntry);
        RosterCrDT.Merge(greater, lesser, _now).Merged.Roster.Find(_alice).ShouldBe(greaterEntry);
    }

    [Fact]
    public void EqualStampsKeepAPresentValueOverAnAbsentOne()
    {
        FieldStamp stamp = new(_now.AddDays(-1), _desktop);
        RosterSnapshot absent = Snapshot(Entry(null, null, null), AllFieldsStamped(stamp, stamp));
        RosterEntry presentEntry = Entry(new DateOnly(2026, 11, 2), 6, _now.AddDays(-1));
        RosterSnapshot present = Snapshot(presentEntry, AllFieldsStamped(stamp, stamp));

        RosterCrDT.Merge(absent, present, _now).Merged.Roster.Find(_alice).ShouldBe(presentEntry);
        RosterCrDT.Merge(present, absent, _now).Merged.Roster.Find(_alice).ShouldBe(presentEntry);
    }

    [Fact]
    public void TombstonesAndTheirRoleHalvesAreKeptThroughTheNinetiethDayExactly()
    {
        FieldStamp atLimit = new(_now - RosterSyncMetadata.TombstoneRetention, _desktop);
        FieldStamp pastLimit = new(atLimit.UpdatedAt.AddTicks(-1), _desktop);
        RosterSnapshot kept = Deleted(new AccountTombstone(
            _alice,
            atLimit,
            ImmutableDictionary<CiRoleHalfKey, FieldStamp>.Empty.Add(_tokenHalf, atLimit).Add(_keyHalf, pastLimit)));
        RosterSnapshot dropped = Deleted(new AccountTombstone(_alice, pastLimit));

        AccountTombstone retained = new(_alice, atLimit, ImmutableDictionary<CiRoleHalfKey, FieldStamp>.Empty.Add(_tokenHalf, atLimit));
        kept.Metadata.PruneExpiredTombstones(_now).Tombstones[_alice].ShouldBe(retained);
        RosterCrDT.Merge(RosterSnapshot.Empty, kept, _now).Merged.Metadata.Tombstones[_alice].ShouldBe(retained);
        RosterCrDT.Merge(kept, kept, _now).Merged.Metadata.Tombstones[_alice].ShouldBe(retained);
        dropped.Metadata.PruneExpiredTombstones(_now).Tombstones.ShouldBeEmpty();
        RosterCrDT.Merge(RosterSnapshot.Empty, dropped, _now).Merged.Metadata.Tombstones.ShouldBeEmpty();
    }

    [Fact]
    public void ARemoteReAddKeepsThisMachinesOwnFieldsAndNoneOfThePeers()
    {
        FieldStamp localCreated = new(_now.AddDays(-3), _desktop);
        FieldStamp deleted = new(_now.AddDays(-2), _laptop);
        FieldStamp reAdded = new(_now.AddDays(-1), _laptop);
        RosterEntry localEntry = new(_alice, Alias: "old", Browser: BrowserFamily.Edge, BrowserProfileDirectory: "Profile 1")
        {
            ConsoleApiKeySetOn = new DateOnly(2026, 11, 1),
            AdminKeySetOn = new DateOnly(2026, 11, 2),
            CiTokenStoredOn = new DateOnly(2026, 11, 3),
        };
        RosterEntry remoteEntry = new(_alice, Alias: "new", Browser: BrowserFamily.Brave, BrowserProfileDirectory: "Profile 9")
        {
            ConsoleApiKeySetOn = new DateOnly(2026, 10, 1),
            AdminKeySetOn = new DateOnly(2026, 10, 2),
            CiTokenStoredOn = new DateOnly(2026, 10, 3),
        };
        RosterSnapshot local = Snapshot(localEntry, AllFieldsStamped(localCreated, localCreated));
        RosterSnapshot remote = Snapshot(remoteEntry, AllFieldsStamped(reAdded, reAdded) with { DeletedBefore = deleted });

        RosterCrDT.Merge(local, remote, _now).Merged.Roster.Find(_alice).ShouldBe(localEntry with { Alias = "new" });
        RosterCrDT.Merge(RosterSnapshot.Empty, remote, _now).Merged.Roster.Find(_alice).ShouldBe(new RosterEntry(_alice, Alias: "new"));
    }
}
