using System.Collections.Immutable;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Tests.Fleet;

public sealed class RosterCrDTTests
{
    private static readonly MachineId _desktop = MachineId.Parse("desktop-01").Value;
    private static readonly MachineId _laptop = MachineId.Parse("laptop-01").Value;
    private static readonly DateTimeOffset _t0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly CiRole _automations = new("AUTOMATIONS", CiSecretScope.Organization, "octo");
    private static readonly CiRole _reviews = new("REVIEWS", CiSecretScope.Organization, "octo");

    private static AccountEmail Email(string value) => AccountEmail.Parse(value).Value;

    [Fact]
    public void ConcurrentOfflineEditsToDifferentFieldsBothSurviveAndMergeIsCommutative()
    {
        AccountEmail alice = Email("alice@example.com");
        Roster baseRoster = Roster.Empty.With(new RosterEntry(alice, Alias: "Initial", Paused: false, Notes: "base"));
        RosterSyncMetadata baseMeta = RosterCrDT.RecordLocalMutation(Roster.Empty, RosterSyncMetadata.Empty, baseRoster, new FieldStamp(_t0, _desktop));

        Roster desktopRoster = baseRoster.With(baseRoster.Find(alice)! with
        {
            Notes = "desktop-note",
            ApiCreditResetDay = 15,
            CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
        });
        RosterSyncMetadata desktopMeta = RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, desktopRoster, new FieldStamp(_t0.AddMinutes(10), _desktop));
        RosterSnapshot desktop = new(desktopRoster, desktopMeta);

        DateTimeOffset exhaustedAt = _t0.AddMinutes(5);
        Roster laptopRoster = baseRoster.With(baseRoster.Find(alice)! with
        {
            Alias = "Laptop-Alias",
            Paused = true,
            ApiCreditExhaustedAt = exhaustedAt,
        });
        RosterSyncMetadata laptopMeta = RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, laptopRoster, new FieldStamp(_t0.AddMinutes(5), _laptop));
        RosterSnapshot laptop = new(laptopRoster, laptopMeta);

        RosterMergeResult desktopFirst = RosterCrDT.Merge(desktop, laptop, _t0.AddHours(1));
        RosterMergeResult laptopFirst = RosterCrDT.Merge(laptop, desktop, _t0.AddHours(1));

        desktopFirst.Changed.ShouldBeTrue();
        laptopFirst.Changed.ShouldBeTrue();

        RosterEntry entryDesktopFirst = desktopFirst.Merged.Roster.Find(alice)!;
        RosterEntry entryLaptopFirst = laptopFirst.Merged.Roster.Find(alice)!;

        entryDesktopFirst.Alias.ShouldBe("Laptop-Alias");
        entryDesktopFirst.Paused.ShouldBeTrue();
        entryDesktopFirst.Notes.ShouldBe("desktop-note");
        entryDesktopFirst.ApiCreditResetDay.ShouldBe(15);
        entryDesktopFirst.ApiCreditExhaustedAt.ShouldBe(exhaustedAt);
        entryDesktopFirst.CostSettingsConfirmedOn.ShouldBe(new DateOnly(2026, 12, 1));

        entryLaptopFirst.ShouldBe(entryDesktopFirst);
        laptopFirst.Merged.Metadata.ShouldBe(desktopFirst.Merged.Metadata);
    }

    [Fact]
    public void SameFieldConflictUsesNewestTimestampThenOrdinalMachineIdDeterministically()
    {
        AccountEmail alice = Email("alice@example.com");
        Roster baseRoster = Roster.Empty.With(new RosterEntry(alice, Notes: "initial"));
        RosterSyncMetadata baseMeta = RosterCrDT.RecordLocalMutation(Roster.Empty, RosterSyncMetadata.Empty, baseRoster, new FieldStamp(_t0, _desktop));

        DateTimeOffset tieTime = _t0.AddMinutes(10);
        Roster desktopRoster = baseRoster.With(baseRoster.Find(alice)! with { Notes = "from-desktop" });
        RosterSyncMetadata desktopMeta = RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, desktopRoster, new FieldStamp(tieTime, _desktop));

        Roster laptopRoster = baseRoster.With(baseRoster.Find(alice)! with { Notes = "from-laptop" });
        RosterSyncMetadata laptopMeta = RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, laptopRoster, new FieldStamp(tieTime, _laptop));

        RosterSnapshot desktop = new(desktopRoster, desktopMeta);
        RosterSnapshot laptop = new(laptopRoster, laptopMeta);

        RosterMergeResult desktopFirst = RosterCrDT.Merge(desktop, laptop, _t0.AddHours(1));
        RosterMergeResult laptopFirst = RosterCrDT.Merge(laptop, desktop, _t0.AddHours(1));

        desktopFirst.Merged.Roster.Find(alice)!.Notes.ShouldBe("from-laptop");
        laptopFirst.Merged.Roster.Find(alice)!.Notes.ShouldBe("from-laptop");
    }

    [Fact]
    public void MachineLocalFieldsStayStrictlyUntouchedOnMergeAndAreClearedOnRemoteImport()
    {
        AccountEmail alice = Email("alice@example.com");
        AccountEmail bob = Email("bob@example.com");

        RosterEntry localAlice = new(
            alice,
            Alias: "Old",
            Browser: BrowserFamily.Chrome,
            BrowserProfileDirectory: "Profile 2",
            Notes: "local")
        {
            ConsoleApiKeySetOn = new DateOnly(2026, 11, 1),
            AdminKeySetOn = new DateOnly(2026, 11, 2),
            CiTokenStoredOn = new DateOnly(2026, 11, 3),
        };
        Roster localRoster = Roster.Empty.With(localAlice);
        RosterSyncMetadata localMeta = RosterCrDT.RecordLocalMutation(Roster.Empty, RosterSyncMetadata.Empty, localRoster, new FieldStamp(_t0, _desktop));

        RosterEntry remoteAlice = new(
            alice,
            Alias: "Renamed-On-Laptop",
            Browser: BrowserFamily.Brave,
            BrowserProfileDirectory: "Profile 9",
            Notes: "remote")
        {
            ConsoleApiKeySetOn = new DateOnly(2026, 12, 10),
            AdminKeySetOn = new DateOnly(2026, 12, 11),
            CiTokenStoredOn = new DateOnly(2026, 12, 12),
        };
        RosterEntry remoteBob = new(
            bob,
            Alias: "New-From-Laptop",
            Browser: BrowserFamily.Edge,
            BrowserProfileDirectory: "Default")
        {
            ConsoleApiKeySetOn = new DateOnly(2026, 12, 5),
            AdminKeySetOn = new DateOnly(2026, 12, 6),
            CiTokenStoredOn = new DateOnly(2026, 12, 7),
        };
        Roster remoteRoster = Roster.Empty.With(remoteAlice).With(remoteBob);
        RosterSyncMetadata remoteMeta = RosterCrDT.RecordLocalMutation(Roster.Empty, RosterSyncMetadata.Empty, remoteRoster, new FieldStamp(_t0.AddMinutes(5), _laptop));

        RosterMergeResult merged = RosterCrDT.Merge(new RosterSnapshot(localRoster, localMeta), new RosterSnapshot(remoteRoster, remoteMeta), _t0.AddHours(1));

        RosterEntry mergedAlice = merged.Merged.Roster.Find(alice)!;
        mergedAlice.Alias.ShouldBe("Renamed-On-Laptop");
        mergedAlice.Notes.ShouldBe("remote");
        mergedAlice.Browser.ShouldBe(BrowserFamily.Chrome);
        mergedAlice.BrowserProfileDirectory.ShouldBe("Profile 2");
        mergedAlice.ConsoleApiKeySetOn.ShouldBe(new DateOnly(2026, 11, 1));
        mergedAlice.AdminKeySetOn.ShouldBe(new DateOnly(2026, 11, 2));
        mergedAlice.CiTokenStoredOn.ShouldBe(new DateOnly(2026, 11, 3));

        RosterEntry mergedBob = merged.Merged.Roster.Find(bob)!;
        mergedBob.Alias.ShouldBe("New-From-Laptop");
        mergedBob.Browser.ShouldBeNull();
        mergedBob.BrowserProfileDirectory.ShouldBeNull();
        mergedBob.ConsoleApiKeySetOn.ShouldBeNull();
        mergedBob.AdminKeySetOn.ShouldBeNull();
        mergedBob.CiTokenStoredOn.ShouldBeNull();
    }

    [Fact]
    public void CiRoleHalfExclusivityResolvesToNewestClaimAndUpdatesTokenDates()
    {
        AccountEmail alice = Email("alice@example.com");
        AccountEmail bob = Email("bob@example.com");
        DateOnly day1 = new(2026, 12, 1);
        DateOnly day2 = new(2026, 12, 2);

        Roster baseRoster = Roster.Empty.With(new RosterEntry(alice)).With(new RosterEntry(bob));
        RosterSyncMetadata baseMeta = RosterCrDT.RecordLocalMutation(Roster.Empty, RosterSyncMetadata.Empty, baseRoster, new FieldStamp(_t0, _desktop));

        Roster desktopRoster = baseRoster.With(
            baseRoster.Find(alice)!.ClaimingToken(_automations, day1, _t0.AddMinutes(1)).ClaimingKey(_automations, day1, _t0.AddMinutes(1)));
        RosterSyncMetadata desktopMeta = RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, desktopRoster, new FieldStamp(_t0.AddMinutes(1), _desktop));

        Roster laptopRoster = baseRoster.With(
            baseRoster.Find(bob)!.ClaimingToken(_automations, day2, _t0.AddMinutes(2)));
        RosterSyncMetadata laptopMeta = RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, laptopRoster, new FieldStamp(_t0.AddMinutes(2), _laptop));

        RosterSnapshot desktop = new(desktopRoster, desktopMeta);
        RosterSnapshot laptop = new(laptopRoster, laptopMeta);

        RosterMergeResult desktopFirst = RosterCrDT.Merge(desktop, laptop, _t0.AddHours(1));
        RosterMergeResult laptopFirst = RosterCrDT.Merge(laptop, desktop, _t0.AddHours(1));

        RosterEntry aliceMerged = desktopFirst.Merged.Roster.Find(alice)!;
        RosterEntry bobMerged = desktopFirst.Merged.Roster.Find(bob)!;

        aliceMerged.CiRoles.ShouldHaveSingleItem();
        aliceMerged.CiRoles[0].HasToken.ShouldBeFalse();
        aliceMerged.CiRoles[0].HasKey.ShouldBeTrue();
        aliceMerged.CiRoles[0].KeySetOn.ShouldBe(day1);
        aliceMerged.CiTokenGeneratedOn.ShouldBeNull();

        bobMerged.CiRoles.ShouldHaveSingleItem();
        bobMerged.CiRoles[0].HasToken.ShouldBeTrue();
        bobMerged.CiRoles[0].TokenSetOn.ShouldBe(day2);
        bobMerged.CiRoles[0].HasKey.ShouldBeFalse();
        bobMerged.CiTokenGeneratedOn.ShouldBe(day2);

        laptopFirst.Merged.Roster.Find(alice).ShouldBe(aliceMerged);
        laptopFirst.Merged.Roster.Find(bob).ShouldBe(bobMerged);
    }

    [Fact]
    public void RoleHalfTombstonePreventsOlderPeerFromResurrectingRemovedRole()
    {
        AccountEmail alice = Email("alice@example.com");
        DateOnly day1 = new(2026, 12, 1);

        Roster initial = Roster.Empty.With(new RosterEntry(alice).ClaimingToken(_reviews, day1, _t0));
        RosterSyncMetadata initialMeta = RosterCrDT.RecordLocalMutation(Roster.Empty, RosterSyncMetadata.Empty, initial, new FieldStamp(_t0, _desktop));
        RosterSnapshot stalePeer = new(initial, initialMeta);

        Roster removed = initial.With(initial.Find(alice)!.WithCiRoles([]));
        RosterSyncMetadata removedMeta = RosterCrDT.RecordLocalMutation(initial, initialMeta, removed, new FieldStamp(_t0.AddMinutes(5), _laptop));
        RosterSnapshot updatedPeer = new(removed, removedMeta);

        RosterMergeResult merged = RosterCrDT.Merge(stalePeer, updatedPeer, _t0.AddHours(1));
        RosterEntry mergedAlice = merged.Merged.Roster.Find(alice)!;

        mergedAlice.CiRoles.ShouldBeEmpty();
        mergedAlice.CiTokenGeneratedOn.ShouldBeNull();
        merged.Merged.Metadata.MetadataFor(alice).CiRoleHalves[new CiRoleHalfKey(_reviews, CiRoleHalf.Token)].IsDeleted.ShouldBeTrue();
    }

    [Fact]
    public void StandaloneCiTokenGeneratedOnExclusivityResolvesToNewestStamp()
    {
        AccountEmail alice = Email("alice@example.com");
        AccountEmail bob = Email("bob@example.com");
        DateOnly day1 = new(2026, 12, 1);
        DateOnly day2 = new(2026, 12, 2);

        Roster baseRoster = Roster.Empty.With(new RosterEntry(alice)).With(new RosterEntry(bob));
        RosterSyncMetadata baseMeta = RosterCrDT.RecordLocalMutation(Roster.Empty, RosterSyncMetadata.Empty, baseRoster, new FieldStamp(_t0, _desktop));

        Roster desktopRoster = baseRoster.With(baseRoster.Find(alice)! with { CiTokenGeneratedOn = day1 });
        RosterSyncMetadata desktopMeta = RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, desktopRoster, new FieldStamp(_t0.AddMinutes(1), _desktop));

        Roster laptopRoster = baseRoster.With(baseRoster.Find(bob)! with { CiTokenGeneratedOn = day2 });
        RosterSyncMetadata laptopMeta = RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, laptopRoster, new FieldStamp(_t0.AddMinutes(3), _laptop));

        RosterMergeResult desktopFirst = RosterCrDT.Merge(new RosterSnapshot(desktopRoster, desktopMeta), new RosterSnapshot(laptopRoster, laptopMeta), _t0.AddHours(1));
        RosterMergeResult laptopFirst = RosterCrDT.Merge(new RosterSnapshot(laptopRoster, laptopMeta), new RosterSnapshot(desktopRoster, desktopMeta), _t0.AddHours(1));

        desktopFirst.Merged.Roster.Find(alice)!.CiTokenGeneratedOn.ShouldBeNull();
        desktopFirst.Merged.Roster.Find(bob)!.CiTokenGeneratedOn.ShouldBe(day2);
        laptopFirst.Merged.Roster.Find(alice)!.CiTokenGeneratedOn.ShouldBeNull();
        laptopFirst.Merged.Roster.Find(bob)!.CiTokenGeneratedOn.ShouldBe(day2);
    }

    [Fact]
    public void AccountDeletionTombstoneDeletesEntryAndNewerReAddSupersedesTombstone()
    {
        AccountEmail alice = Email("alice@example.com");

        Roster initial = Roster.Empty.With(new RosterEntry(alice, Alias: "v1"));
        RosterSyncMetadata initialMeta = RosterCrDT.RecordLocalMutation(Roster.Empty, RosterSyncMetadata.Empty, initial, new FieldStamp(_t0, _desktop));

        Roster deletedRoster = initial.Without(alice);
        RosterSyncMetadata deletedMeta = RosterCrDT.RecordLocalMutation(initial, initialMeta, deletedRoster, new FieldStamp(_t0.AddMinutes(10), _laptop));
        RosterSnapshot laptopDeleted = new(deletedRoster, deletedMeta);

        RosterMergeResult afterDelete = RosterCrDT.Merge(new RosterSnapshot(initial, initialMeta), laptopDeleted, _t0.AddHours(1));
        afterDelete.Merged.Roster.Find(alice).ShouldBeNull();
        afterDelete.Merged.Metadata.Tombstones.ContainsKey(alice).ShouldBeTrue();

        Roster reAddedRoster = afterDelete.Merged.Roster.With(new RosterEntry(alice, Alias: "v2"));
        RosterSyncMetadata reAddedMeta = RosterCrDT.RecordLocalMutation(afterDelete.Merged.Roster, afterDelete.Merged.Metadata, reAddedRoster, new FieldStamp(_t0.AddMinutes(20), _desktop));
        RosterSnapshot desktopReAdded = new(reAddedRoster, reAddedMeta);

        RosterMergeResult resurrected = RosterCrDT.Merge(laptopDeleted, desktopReAdded, _t0.AddHours(1));
        resurrected.Merged.Roster.Find(alice)!.Alias.ShouldBe("v2");
        resurrected.Merged.Metadata.Tombstones.ContainsKey(alice).ShouldBeFalse();
    }

    [Fact]
    public void TombstonesOlderThan90DaysArePrunedDuringMerge()
    {
        AccountEmail deletedAccount = Email("gone@example.com");
        AccountEmail alice = Email("alice@example.com");

        RosterSyncMetadata meta = new(
            ImmutableDictionary<AccountEmail, RosterEntrySyncMetadata>.Empty.Add(
                alice,
                RosterEntrySyncMetadata.Empty with
                {
                    CreatedAt = new FieldStamp(_t0, _desktop),
                    CiRoleHalves = ImmutableDictionary<CiRoleHalfKey, CiRoleHalfStamp>.Empty.Add(
                        new CiRoleHalfKey(_reviews, CiRoleHalf.Token),
                        new CiRoleHalfStamp(new FieldStamp(_t0, _desktop), IsDeleted: true)),
                }),
            ImmutableDictionary<AccountEmail, AccountTombstone>.Empty.Add(
                deletedAccount,
                new AccountTombstone(deletedAccount, new FieldStamp(_t0, _laptop))));

        RosterSnapshot snapshot = new(Roster.Empty.With(new RosterEntry(alice)), meta);

        RosterMergeResult at89Days = RosterCrDT.Merge(snapshot, RosterSnapshot.Empty, _t0.AddDays(89));
        at89Days.Merged.Metadata.Tombstones.ContainsKey(deletedAccount).ShouldBeTrue();
        at89Days.Merged.Metadata.MetadataFor(alice).CiRoleHalves.ContainsKey(new CiRoleHalfKey(_reviews, CiRoleHalf.Token)).ShouldBeTrue();

        RosterMergeResult at91Days = RosterCrDT.Merge(snapshot, RosterSnapshot.Empty, _t0.AddDays(91));
        at91Days.Merged.Metadata.Tombstones.ShouldBeEmpty();
        at91Days.Merged.Metadata.MetadataFor(alice).CiRoleHalves.ShouldBeEmpty();
    }

    [Fact]
    public void ExplicitClearToNullPropagatesOverOlderNonNullValue()
    {
        AccountEmail alice = Email("alice@example.com");
        Roster baseRoster = Roster.Empty.With(new RosterEntry(alice, Notes: "keep-me", Paused: true));
        RosterSyncMetadata baseMeta = RosterCrDT.RecordLocalMutation(Roster.Empty, RosterSyncMetadata.Empty, baseRoster, new FieldStamp(_t0, _desktop));

        Roster cleared = baseRoster.With(baseRoster.Find(alice)! with { Notes = null, Paused = false });
        RosterSyncMetadata clearedMeta = RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, cleared, new FieldStamp(_t0.AddMinutes(5), _laptop));

        RosterMergeResult merged = RosterCrDT.Merge(new RosterSnapshot(baseRoster, baseMeta), new RosterSnapshot(cleared, clearedMeta), _t0.AddHours(1));
        RosterEntry entry = merged.Merged.Roster.Find(alice)!;

        entry.Notes.ShouldBeNull();
        entry.Paused.ShouldBeFalse();
    }

    [Fact]
    public void ThreePeerCiRoleHalfExclusivityAndDeletionAreStrictlyAssociativeAndCommutative()
    {
        MachineId peerC = MachineId.Parse("workstation-03").Value;
        AccountEmail alice = Email("alice@example.com");
        AccountEmail bob = Email("bob@example.com");
        DateOnly day1 = new(2026, 12, 1);
        DateOnly day2 = new(2026, 12, 2);
        DateTimeOffset now = _t0.AddHours(1);

        Roster baseRoster = Roster.Empty.With(new RosterEntry(alice)).With(new RosterEntry(bob));
        RosterSyncMetadata baseMeta = RosterCrDT.RecordLocalMutation(Roster.Empty, RosterSyncMetadata.Empty, baseRoster, new FieldStamp(_t0, _desktop));

        Roster rosterA = baseRoster.With(baseRoster.Find(alice)!.ClaimingToken(_automations, day1, _t0.AddMinutes(1)));
        RosterSnapshot peerA = new(rosterA, RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, rosterA, new FieldStamp(_t0.AddMinutes(1), _desktop)));

        Roster rosterB = baseRoster.With(baseRoster.Find(bob)!.ClaimingToken(_automations, day2, _t0.AddMinutes(2)));
        RosterSnapshot peerB = new(rosterB, RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, rosterB, new FieldStamp(_t0.AddMinutes(2), _laptop)));

        Roster rosterC = rosterB.With(rosterB.Find(bob)!.WithCiRoles([]));
        RosterSnapshot peerCState = new(rosterC, RosterCrDT.RecordLocalMutation(rosterB, peerB.Metadata, rosterC, new FieldStamp(_t0.AddMinutes(3), peerC)));

        RosterSnapshot abThenC = RosterCrDT.Merge(RosterCrDT.Merge(peerA, peerB, now).Merged, peerCState, now).Merged;
        RosterSnapshot aThenBc = RosterCrDT.Merge(peerA, RosterCrDT.Merge(peerB, peerCState, now).Merged, now).Merged;
        RosterSnapshot acThenB = RosterCrDT.Merge(RosterCrDT.Merge(peerA, peerCState, now).Merged, peerB, now).Merged;

        abThenC.Roster.Find(alice)!.CiRoles.ShouldBeEmpty();
        abThenC.Roster.Find(bob)!.CiRoles.ShouldBeEmpty();

        aThenBc.Roster.Entries.ShouldBe(abThenC.Roster.Entries);
        aThenBc.Metadata.ShouldBe(abThenC.Metadata);
        acThenB.Roster.Entries.ShouldBe(abThenC.Roster.Entries);
        acThenB.Metadata.ShouldBe(abThenC.Metadata);
    }

    [Fact]
    public void ThreePeerConcurrentCiRoleClaimantsConvergeIdenticallyAcrossAllMergeOrders()
    {
        MachineId peerC = MachineId.Parse("workstation-03").Value;
        AccountEmail alice = Email("alice@example.com");
        AccountEmail bob = Email("bob@example.com");
        AccountEmail carol = Email("carol@example.com");
        DateOnly day = new(2026, 12, 1);
        DateTimeOffset now = _t0.AddHours(1);

        Roster baseRoster = Roster.Empty.With(new RosterEntry(alice)).With(new RosterEntry(bob)).With(new RosterEntry(carol));
        RosterSyncMetadata baseMeta = RosterCrDT.RecordLocalMutation(Roster.Empty, RosterSyncMetadata.Empty, baseRoster, new FieldStamp(_t0, _desktop));

        Roster rA = baseRoster.With(baseRoster.Find(alice)!.ClaimingToken(_automations, day, _t0.AddMinutes(1)));
        RosterSnapshot sA = new(rA, RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, rA, new FieldStamp(_t0.AddMinutes(1), _desktop)));

        Roster rB = baseRoster.With(baseRoster.Find(bob)!.ClaimingToken(_automations, day, _t0.AddMinutes(2)));
        RosterSnapshot sB = new(rB, RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, rB, new FieldStamp(_t0.AddMinutes(2), _laptop)));

        Roster rC = baseRoster.With(baseRoster.Find(carol)!.ClaimingToken(_automations, day, _t0.AddMinutes(3)));
        RosterSnapshot sC = new(rC, RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, rC, new FieldStamp(_t0.AddMinutes(3), peerC)));

        RosterSnapshot abC = RosterCrDT.Merge(RosterCrDT.Merge(sA, sB, now).Merged, sC, now).Merged;
        RosterSnapshot aBc = RosterCrDT.Merge(sA, RosterCrDT.Merge(sB, sC, now).Merged, now).Merged;
        RosterSnapshot acB = RosterCrDT.Merge(RosterCrDT.Merge(sA, sC, now).Merged, sB, now).Merged;

        abC.Roster.Find(alice)!.CiRoles.ShouldBeEmpty();
        abC.Roster.Find(bob)!.CiRoles.ShouldBeEmpty();
        abC.Roster.Find(carol)!.CiRoles.ShouldHaveSingleItem();

        aBc.Roster.Entries.ShouldBe(abC.Roster.Entries);
        aBc.Metadata.ShouldBe(abC.Metadata);
        acB.Roster.Entries.ShouldBe(abC.Roster.Entries);
        acB.Metadata.ShouldBe(abC.Metadata);
    }

    [Fact]
    public void DeleteThenReAddDoesNotResurrectStaleFieldsAndIsAssociativeAcrossThreePeers()
    {
        AccountEmail alice = Email("alice@example.com");
        DateOnly day = new(2026, 12, 1);
        DateTimeOffset now = _t0.AddHours(1);

        Roster initial = Roster.Empty.With(new RosterEntry(
            alice,
            Alias: "OldAlias",
            Browser: BrowserFamily.Chrome,
            BrowserProfileDirectory: "Profile 1",
            Paused: true,
            Notes: "OldNote").ClaimingToken(_automations, day, _t0));
        RosterSyncMetadata initialMeta = RosterCrDT.RecordLocalMutation(Roster.Empty, RosterSyncMetadata.Empty, initial, new FieldStamp(_t0, _desktop));
        RosterSnapshot peerA = new(initial, initialMeta);

        Roster deletedRoster = initial.Without(alice);
        RosterSyncMetadata deletedMeta = RosterCrDT.RecordLocalMutation(initial, initialMeta, deletedRoster, new FieldStamp(_t0.AddMinutes(10), _laptop));
        RosterSnapshot peerC = new(deletedRoster, deletedMeta);

        Roster reAddedRoster = deletedRoster.With(new RosterEntry(alice));
        RosterSyncMetadata reAddedMeta = RosterCrDT.RecordLocalMutation(deletedRoster, deletedMeta, reAddedRoster, new FieldStamp(_t0.AddMinutes(20), _laptop));
        RosterSnapshot peerB = new(reAddedRoster, reAddedMeta);

        RosterSnapshot abThenC = RosterCrDT.Merge(RosterCrDT.Merge(peerA, peerB, now).Merged, peerC, now).Merged;
        RosterSnapshot acThenB = RosterCrDT.Merge(RosterCrDT.Merge(peerA, peerC, now).Merged, peerB, now).Merged;

        RosterEntry entryAbC = abThenC.Roster.Find(alice)!;
        entryAbC.Alias.ShouldBeNull();
        entryAbC.Notes.ShouldBeNull();
        entryAbC.Paused.ShouldBeFalse();
        entryAbC.CiRoles.ShouldBeEmpty();
        entryAbC.Browser.ShouldBe(BrowserFamily.Chrome);
        entryAbC.BrowserProfileDirectory.ShouldBe("Profile 1");
        abThenC.Metadata.Tombstones.ContainsKey(alice).ShouldBeFalse();

        RosterSnapshot peerAShared = RosterCrDT.StripMachineLocalFields(peerA);
        RosterSnapshot order1 = RosterCrDT.Merge(RosterCrDT.Merge(peerAShared, peerB, now).Merged, peerC, now).Merged;
        RosterSnapshot order2 = RosterCrDT.Merge(RosterCrDT.Merge(peerAShared, peerC, now).Merged, peerB, now).Merged;
        RosterSnapshot order3 = RosterCrDT.Merge(peerAShared, RosterCrDT.Merge(peerB, peerC, now).Merged, now).Merged;

        order2.Roster.Entries.ShouldBe(order1.Roster.Entries);
        order2.Metadata.ShouldBe(order1.Metadata);
        order3.Roster.Entries.ShouldBe(order1.Roster.Entries);
        order3.Metadata.ShouldBe(order1.Metadata);
        RosterCrDT.StripMachineLocalFields(acThenB.Roster.Find(alice)!)
            .ShouldBe(RosterCrDT.StripMachineLocalFields(entryAbC));
        acThenB.Metadata.ShouldBe(abThenC.Metadata);
    }

    [Fact]
    public void ThreePeerStandaloneCiTokenExclusivityAndRoleRemovalAreAssociativeAndDoNotClobberOtherStandaloneAccounts()
    {
        MachineId peerC = MachineId.Parse("workstation-03").Value;
        AccountEmail alice = Email("alice@example.com");
        AccountEmail bob = Email("bob@example.com");
        DateOnly day1 = new(2026, 12, 1);
        DateOnly day2 = new(2026, 12, 2);
        DateTimeOffset now = _t0.AddHours(1);

        Roster baseRoster = Roster.Empty.With(new RosterEntry(alice)).With(new RosterEntry(bob));
        RosterSyncMetadata baseMeta = RosterCrDT.RecordLocalMutation(Roster.Empty, RosterSyncMetadata.Empty, baseRoster, new FieldStamp(_t0, _desktop));

        Roster rA = baseRoster.With(baseRoster.Find(alice)! with { CiTokenGeneratedOn = day1 });
        RosterSnapshot sA = new(rA, RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, rA, new FieldStamp(_t0.AddMinutes(1), _desktop)));

        Roster rB = baseRoster.With(baseRoster.Find(bob)! with { CiTokenGeneratedOn = day2 });
        RosterSnapshot sB = new(rB, RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, rB, new FieldStamp(_t0.AddMinutes(2), _laptop)));

        Roster rC = rB.With(rB.Find(bob)! with { CiTokenGeneratedOn = null });
        RosterSnapshot sC = new(rC, RosterCrDT.RecordLocalMutation(rB, sB.Metadata, rC, new FieldStamp(_t0.AddMinutes(3), peerC)));

        RosterSnapshot abC = RosterCrDT.Merge(RosterCrDT.Merge(sA, sB, now).Merged, sC, now).Merged;
        RosterSnapshot aBc = RosterCrDT.Merge(sA, RosterCrDT.Merge(sB, sC, now).Merged, now).Merged;

        abC.Roster.Find(alice)!.CiTokenGeneratedOn.ShouldBeNull();
        abC.Roster.Find(bob)!.CiTokenGeneratedOn.ShouldBeNull();
        aBc.Roster.Entries.ShouldBe(abC.Roster.Entries);
        aBc.Metadata.ShouldBe(abC.Metadata);

        Roster withBoth = baseRoster
            .With(baseRoster.Find(alice)!.ClaimingToken(_automations, day1, _t0.AddMinutes(1)))
            .With(baseRoster.Find(bob)! with { CiTokenGeneratedOn = day2 });
        RosterSyncMetadata withBothMeta = RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, withBoth, new FieldStamp(_t0.AddMinutes(1), _desktop));

        Roster aliceRoleRemoved = withBoth.With(withBoth.Find(alice)!.WithCiRoles([]));
        RosterSyncMetadata aliceRemovedMeta = RosterCrDT.RecordLocalMutation(withBoth, withBothMeta, aliceRoleRemoved, new FieldStamp(_t0.AddMinutes(10), _laptop));

        RosterMergeResult merged = RosterCrDT.Merge(
            new RosterSnapshot(withBoth, withBothMeta),
            new RosterSnapshot(aliceRoleRemoved, aliceRemovedMeta),
            now);

        merged.Merged.Roster.Find(alice)!.CiTokenGeneratedOn.ShouldBeNull();
        merged.Merged.Roster.Find(bob)!.CiTokenGeneratedOn.ShouldBe(day2);
    }

    [Fact]
    public void AccountDeleteRetainsRoleHalfDeletionEvidenceForAssociativeThreePeerMerge()
    {
        MachineId peerC = MachineId.Parse("workstation-03").Value;
        AccountEmail alice = Email("alice@example.com");
        AccountEmail bob = Email("bob@example.com");
        DateOnly day1 = new(2026, 12, 1);
        DateOnly day2 = new(2026, 12, 2);
        DateTimeOffset now = _t0.AddHours(1);

        Roster baseRoster = Roster.Empty.With(new RosterEntry(alice)).With(new RosterEntry(bob));
        RosterSyncMetadata baseMeta = RosterCrDT.RecordLocalMutation(Roster.Empty, RosterSyncMetadata.Empty, baseRoster, new FieldStamp(_t0, _desktop));

        Roster rosterA = baseRoster.With(baseRoster.Find(alice)!.ClaimingToken(_automations, day1, _t0.AddMinutes(1)));
        RosterSnapshot peerA = new(rosterA, RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, rosterA, new FieldStamp(_t0.AddMinutes(1), _desktop)));

        Roster rosterB = baseRoster.With(baseRoster.Find(bob)!.ClaimingToken(_automations, day2, _t0.AddMinutes(2)));
        RosterSnapshot peerB = new(rosterB, RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, rosterB, new FieldStamp(_t0.AddMinutes(2), _laptop)));

        Roster rosterC = rosterB.Without(bob);
        RosterSnapshot peerCState = new(rosterC, RosterCrDT.RecordLocalMutation(rosterB, peerB.Metadata, rosterC, new FieldStamp(_t0.AddMinutes(3), peerC)));

        RosterSnapshot abThenC = RosterCrDT.Merge(RosterCrDT.Merge(peerA, peerB, now).Merged, peerCState, now).Merged;
        RosterSnapshot aThenBc = RosterCrDT.Merge(peerA, RosterCrDT.Merge(peerB, peerCState, now).Merged, now).Merged;
        RosterSnapshot acThenB = RosterCrDT.Merge(RosterCrDT.Merge(peerA, peerCState, now).Merged, peerB, now).Merged;

        abThenC.Roster.Find(bob).ShouldBeNull();
        abThenC.Roster.Find(alice)!.CiRoles.ShouldBeEmpty();
        abThenC.Roster.Find(alice)!.CiTokenGeneratedOn.ShouldBeNull();
        abThenC.Metadata.Tombstones[bob].DeletedCiRoleHalves.ContainsKey(new CiRoleHalfKey(_automations, CiRoleHalf.Token)).ShouldBeTrue();

        aThenBc.Roster.Entries.ShouldBe(abThenC.Roster.Entries);
        aThenBc.Metadata.ShouldBe(abThenC.Metadata);
        acThenB.Roster.Entries.ShouldBe(abThenC.Roster.Entries);
        acThenB.Metadata.ShouldBe(abThenC.Metadata);

        Roster rosterCFromBase = baseRoster.Without(bob);
        RosterSnapshot peerCFromBase = new(
            rosterCFromBase,
            RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, rosterCFromBase, new FieldStamp(_t0.AddMinutes(3), peerC)));

        RosterSnapshot baseAbThenC = RosterCrDT.Merge(RosterCrDT.Merge(peerA, peerB, now).Merged, peerCFromBase, now).Merged;
        RosterSnapshot baseAThenBc = RosterCrDT.Merge(peerA, RosterCrDT.Merge(peerB, peerCFromBase, now).Merged, now).Merged;
        RosterSnapshot baseAcThenB = RosterCrDT.Merge(RosterCrDT.Merge(peerA, peerCFromBase, now).Merged, peerB, now).Merged;

        baseAThenBc.Roster.Entries.ShouldBe(baseAbThenC.Roster.Entries);
        baseAThenBc.Metadata.ShouldBe(baseAbThenC.Metadata);
        baseAcThenB.Roster.Entries.ShouldBe(baseAbThenC.Roster.Entries);
        baseAcThenB.Metadata.ShouldBe(baseAbThenC.Metadata);
    }

    [Fact]
    public void UnstampedLegacyTokenHalfLosingExclusivityNullsCiTokenGeneratedOnUnlessNewerStandaloneStampExists()
    {
        AccountEmail alice = Email("alice@example.com");
        AccountEmail bob = Email("bob@example.com");
        DateOnly day1 = new(2026, 12, 1);
        DateOnly day2 = new(2026, 12, 2);
        DateTimeOffset now = _t0.AddHours(1);

        Roster legacyRoster = Roster.Empty.With(new RosterEntry(alice).ClaimingToken(_automations, day1, _t0));
        RosterSnapshot legacyPeer = new(legacyRoster, RosterSyncMetadata.Empty);

        Roster modernRoster = Roster.Empty.With(new RosterEntry(bob).ClaimingToken(_automations, day2, _t0.AddMinutes(5)));
        RosterSyncMetadata modernMeta = RosterCrDT.RecordLocalMutation(
            Roster.Empty,
            RosterSyncMetadata.Empty,
            modernRoster,
            new FieldStamp(_t0.AddMinutes(5), _laptop));
        RosterSnapshot modernPeer = new(modernRoster, modernMeta);

        RosterMergeResult merged = RosterCrDT.Merge(legacyPeer, modernPeer, now);

        RosterEntry mergedAlice = merged.Merged.Roster.Find(alice)!;
        mergedAlice.CiRoles.ShouldBeEmpty();
        mergedAlice.CiTokenGeneratedOn.ShouldBeNull("losing an unstamped legacy token half must not leave a phantom standalone token claim");
        merged.Merged.Roster.Find(bob)!.CiTokenGeneratedOn.ShouldBe(day2);

        DateOnly standaloneDay = new(2026, 12, 3);
        RosterSyncMetadata explicitStandaloneMeta = RosterSyncMetadata.Empty with
        {
            Entries = ImmutableDictionary<AccountEmail, RosterEntrySyncMetadata>.Empty.Add(
                alice,
                RosterEntrySyncMetadata.Empty with
                {
                    CiTokenGeneratedOn = new FieldStamp(_t0.AddMinutes(10), _desktop),
                }),
        };
        RosterSnapshot legacyWithExplicitStandalone = new(
            Roster.Empty.With(new RosterEntry(alice).ClaimingToken(_automations, day1, _t0) with { CiTokenGeneratedOn = standaloneDay }),
            explicitStandaloneMeta);

        RosterMergeResult mergedWithStandalone = RosterCrDT.Merge(legacyWithExplicitStandalone, modernPeer, now);
        mergedWithStandalone.Merged.Roster.Find(alice)!.CiRoles.ShouldBeEmpty();
        mergedWithStandalone.Merged.Roster.Find(alice)!.CiTokenGeneratedOn.ShouldBe(standaloneDay);
    }

    [Fact]
    public void AccountDeleteThenReAddFromBaseRetainsKilledRoleHalfEvidenceAssociativelyAcrossThreePeers()
    {
        MachineId peerC = MachineId.Parse("workstation-03").Value;
        AccountEmail alice = Email("alice@example.com");
        AccountEmail bob = Email("bob@example.com");
        DateOnly day1 = new(2026, 12, 1);
        DateOnly day2 = new(2026, 12, 2);
        DateTimeOffset now = _t0.AddHours(1);

        Roster baseRoster = Roster.Empty.With(new RosterEntry(alice)).With(new RosterEntry(bob));
        RosterSyncMetadata baseMeta = RosterCrDT.RecordLocalMutation(Roster.Empty, RosterSyncMetadata.Empty, baseRoster, new FieldStamp(_t0, _desktop));

        Roster rosterA = baseRoster.With(baseRoster.Find(alice)!.ClaimingToken(_automations, day1, _t0.AddMinutes(1)));
        RosterSnapshot peerA = new(rosterA, RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, rosterA, new FieldStamp(_t0.AddMinutes(1), _desktop)));

        Roster rosterB = baseRoster.With(baseRoster.Find(bob)!.ClaimingToken(_automations, day2, _t0.AddMinutes(2)));
        RosterSnapshot peerB = new(rosterB, RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, rosterB, new FieldStamp(_t0.AddMinutes(2), _laptop)));

        Roster deletedBob = baseRoster.Without(bob);
        RosterSyncMetadata deletedBobMeta = RosterCrDT.RecordLocalMutation(baseRoster, baseMeta, deletedBob, new FieldStamp(_t0.AddMinutes(3), peerC));
        Roster reAddedBob = deletedBob.With(new RosterEntry(bob, Alias: "Bob Reborn"));
        RosterSyncMetadata reAddedBobMeta = RosterCrDT.RecordLocalMutation(deletedBob, deletedBobMeta, reAddedBob, new FieldStamp(_t0.AddMinutes(4), peerC));
        RosterSnapshot peerCState = new(reAddedBob, reAddedBobMeta);

        RosterSnapshot abThenC = RosterCrDT.Merge(RosterCrDT.Merge(peerA, peerB, now).Merged, peerCState, now).Merged;
        RosterSnapshot aThenBc = RosterCrDT.Merge(peerA, RosterCrDT.Merge(peerB, peerCState, now).Merged, now).Merged;
        RosterSnapshot acThenB = RosterCrDT.Merge(RosterCrDT.Merge(peerA, peerCState, now).Merged, peerB, now).Merged;

        abThenC.Roster.Find(alice)!.CiRoles.ShouldBeEmpty();
        abThenC.Roster.Find(alice)!.CiTokenGeneratedOn.ShouldBeNull();
        abThenC.Roster.Find(bob)!.Alias.ShouldBe("Bob Reborn");
        abThenC.Roster.Find(bob)!.CiRoles.ShouldBeEmpty();

        aThenBc.Roster.Entries.ShouldBe(abThenC.Roster.Entries);
        aThenBc.Metadata.ShouldBe(abThenC.Metadata);
        acThenB.Roster.Entries.ShouldBe(abThenC.Roster.Entries);
        acThenB.Metadata.ShouldBe(abThenC.Metadata);
    }

    [Fact]
    public void FutureSkewedRemoteTombstoneAndFieldStampsAreRejectedAndCannotBlockLaterReAdd()
    {
        AccountEmail alice = Email("alice@example.com");
        AccountEmail bob = Email("bob@example.com");
        AccountEmail charlie = Email("charlie@example.com");
        DateTimeOffset mergeNow = _t0.AddHours(1);
        DateTimeOffset farFuture = mergeNow.AddYears(2);
        DateOnly futureDay = new(2028, 12, 1);

        Roster initial = Roster.Empty.With(new RosterEntry(alice, Notes: "initial")).With(new RosterEntry(bob, Notes: "honest"));
        RosterSyncMetadata initialMeta = RosterCrDT.RecordLocalMutation(Roster.Empty, RosterSyncMetadata.Empty, initial, new FieldStamp(_t0, _desktop));
        RosterSnapshot local = new(initial, initialMeta);

        Roster validAliasEdit = initial.With(initial.Find(bob)! with { Alias = "ValidAlias" });
        RosterSyncMetadata validAliasMeta = RosterCrDT.RecordLocalMutation(initial, initialMeta, validAliasEdit, new FieldStamp(_t0.AddMinutes(5), _laptop));

        Roster skewedMutations = validAliasEdit
            .Without(alice)
            .With(validAliasEdit.Find(bob)!.ClaimingToken(_automations, futureDay, farFuture) with { Notes = "skewed-edit" })
            .With(new RosterEntry(charlie, Alias: "FutureAccount"));
        RosterSyncMetadata skewedMeta = RosterCrDT.RecordLocalMutation(validAliasEdit, validAliasMeta, skewedMutations, new FieldStamp(farFuture, _laptop));
        RosterSnapshot skewedRemote = new(skewedMutations, skewedMeta);

        RosterMergeResult afterSkewed = RosterCrDT.Merge(local, skewedRemote, mergeNow);
        afterSkewed.Merged.Roster.Find(alice).ShouldNotBeNull("far-future remote tombstone must be rejected");
        afterSkewed.Merged.Metadata.Tombstones.ContainsKey(alice).ShouldBeFalse();
        afterSkewed.Merged.Roster.Find(bob)!.Alias.ShouldBe("ValidAlias", "in-window remote field edits on the same account must still merge");
        afterSkewed.Merged.Roster.Find(bob)!.Notes.ShouldBe("honest", "far-future remote field stamps must be rejected");
        afterSkewed.Merged.Roster.Find(bob)!.CiRoles.ShouldBeEmpty("far-future remote CI role claims must be rejected");
        afterSkewed.Merged.Roster.Find(bob)!.CiTokenGeneratedOn.ShouldBeNull();
        afterSkewed.Merged.Roster.Find(charlie).ShouldBeNull("far-future remote account creation must be rejected");

        DateTimeOffset legitDeleteAt = mergeNow.AddMinutes(1);
        Roster legitDeleted = afterSkewed.Merged.Roster.Without(alice);
        RosterSyncMetadata legitDeletedMeta = RosterCrDT.RecordLocalMutation(
            afterSkewed.Merged.Roster,
            afterSkewed.Merged.Metadata,
            legitDeleted,
            new FieldStamp(legitDeleteAt, _desktop));

        DateTimeOffset reAddAt = mergeNow.AddMinutes(2);
        Roster reAddedRoster = legitDeleted
            .With(new RosterEntry(alice, Alias: "Recovered"))
            .With(legitDeleted.Find(bob)! with { Notes = "recovered-note" });
        RosterSyncMetadata reAddedMeta = RosterCrDT.RecordLocalMutation(
            legitDeleted,
            legitDeletedMeta,
            reAddedRoster,
            new FieldStamp(reAddAt, _desktop));
        RosterSnapshot reAdded = new(reAddedRoster, reAddedMeta);

        RosterMergeResult resyncLater = RosterCrDT.Merge(reAdded, skewedRemote, reAddAt.AddMinutes(10));
        resyncLater.Merged.Roster.Find(alice)!.Alias.ShouldBe("Recovered");
        resyncLater.Merged.Metadata.Tombstones.ContainsKey(alice).ShouldBeFalse();
        resyncLater.Merged.Roster.Find(bob)!.Notes.ShouldBe("recovered-note");

        RosterMergeResult resyncNextDay = RosterCrDT.Merge(resyncLater.Merged, skewedRemote, reAddAt.AddDays(1));
        resyncNextDay.Merged.Roster.Find(alice)!.Alias.ShouldBe("Recovered");
        resyncNextDay.Merged.Roster.Find(bob)!.Notes.ShouldBe("recovered-note");

        DateTimeOffset withinSkew = mergeNow.AddMinutes(4);
        Roster slightSkewDelete = initial.Without(alice);
        RosterSyncMetadata slightSkewMeta = RosterCrDT.RecordLocalMutation(initial, initialMeta, slightSkewDelete, new FieldStamp(withinSkew, _laptop));
        RosterMergeResult acceptedWithinSkew = RosterCrDT.Merge(local, new RosterSnapshot(slightSkewDelete, slightSkewMeta), mergeNow);
        acceptedWithinSkew.Merged.Roster.Find(alice).ShouldBeNull();
        acceptedWithinSkew.Merged.Metadata.Tombstones[alice].DeletedAt.ShouldBe(withinSkew);
    }
}
