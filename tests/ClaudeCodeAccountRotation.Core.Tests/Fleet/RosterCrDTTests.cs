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

    private static RosterSnapshot Seed(Roster roster) => Edit(RosterSnapshot.Empty, roster, _t0, _desktop);

    private static RosterSnapshot Edit(RosterSnapshot before, Roster after, DateTimeOffset at, MachineId machine) =>
        new(after, RosterCrDT.RecordLocalMutation(before.Roster, before.Metadata, after, new FieldStamp(at, machine)));

    private static RosterSnapshot ShouldConvergeInEveryOrder(RosterSnapshot a, RosterSnapshot b, RosterSnapshot c, DateTimeOffset now)
    {
        RosterSnapshot abThenC = RosterCrDT.Merge(RosterCrDT.Merge(a, b, now).Merged, c, now).Merged;
        RosterSnapshot aThenBc = RosterCrDT.Merge(a, RosterCrDT.Merge(b, c, now).Merged, now).Merged;
        RosterSnapshot acThenB = RosterCrDT.Merge(RosterCrDT.Merge(a, c, now).Merged, b, now).Merged;

        aThenBc.Roster.Entries.ShouldBe(abThenC.Roster.Entries);
        aThenBc.Metadata.ShouldBe(abThenC.Metadata);
        acThenB.Roster.Entries.ShouldBe(abThenC.Roster.Entries);
        acThenB.Metadata.ShouldBe(abThenC.Metadata);
        return abThenC;
    }

    [Fact]
    public void ConcurrentOfflineEditsToDifferentFieldsBothSurviveAndMergeIsCommutative()
    {
        AccountEmail alice = Email("alice@example.com");
        RosterSnapshot baseline = Seed(Roster.Empty.With(new RosterEntry(alice, Alias: "Initial", Paused: false, Notes: "base")));

        RosterSnapshot desktop = Edit(baseline, baseline.Roster.With(baseline.Roster.Find(alice)! with
        {
            Notes = "desktop-note",
            ApiCreditResetDay = 15,
            CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
        }), _t0.AddMinutes(10), _desktop);

        DateTimeOffset exhaustedAt = _t0.AddMinutes(5);
        RosterSnapshot laptop = Edit(baseline, baseline.Roster.With(baseline.Roster.Find(alice)! with
        {
            Alias = "Laptop-Alias",
            Paused = true,
            ApiCreditExhaustedAt = exhaustedAt,
        }), _t0.AddMinutes(5), _laptop);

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
        RosterSnapshot baseline = Seed(Roster.Empty.With(new RosterEntry(alice, Notes: "initial")));

        DateTimeOffset tieTime = _t0.AddMinutes(10);
        RosterSnapshot desktop = Edit(baseline, baseline.Roster.With(baseline.Roster.Find(alice)! with { Notes = "from-desktop" }), tieTime, _desktop);

        RosterSnapshot laptop = Edit(baseline, baseline.Roster.With(baseline.Roster.Find(alice)! with { Notes = "from-laptop" }), tieTime, _laptop);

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
        RosterSnapshot local = Seed(Roster.Empty.With(localAlice));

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
        RosterSnapshot remote = Edit(RosterSnapshot.Empty, Roster.Empty.With(remoteAlice).With(remoteBob), _t0.AddMinutes(5), _laptop);

        RosterMergeResult merged = RosterCrDT.Merge(local, remote, _t0.AddHours(1));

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

        RosterSnapshot baseline = Seed(Roster.Empty.With(new RosterEntry(alice)).With(new RosterEntry(bob)));

        RosterSnapshot desktop = Edit(baseline, baseline.Roster.With(
            baseline.Roster.Find(alice)!.ClaimingToken(_automations, day1, _t0.AddMinutes(1)).ClaimingKey(_automations, day1, _t0.AddMinutes(1))), _t0.AddMinutes(1), _desktop);

        RosterSnapshot laptop = Edit(baseline, baseline.Roster.With(
            baseline.Roster.Find(bob)!.ClaimingToken(_automations, day2, _t0.AddMinutes(2))), _t0.AddMinutes(2), _laptop);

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

        RosterSnapshot stalePeer = Seed(Roster.Empty.With(new RosterEntry(alice).ClaimingToken(_reviews, day1, _t0)));

        RosterSnapshot updatedPeer = Edit(stalePeer, stalePeer.Roster.With(stalePeer.Roster.Find(alice)!.WithCiRoles([])), _t0.AddMinutes(5), _laptop);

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

        RosterSnapshot baseline = Seed(Roster.Empty.With(new RosterEntry(alice)).With(new RosterEntry(bob)));

        RosterSnapshot desktop = Edit(baseline, baseline.Roster.With(baseline.Roster.Find(alice)! with { CiTokenGeneratedOn = day1 }), _t0.AddMinutes(1), _desktop);

        RosterSnapshot laptop = Edit(baseline, baseline.Roster.With(baseline.Roster.Find(bob)! with { CiTokenGeneratedOn = day2 }), _t0.AddMinutes(3), _laptop);

        RosterMergeResult desktopFirst = RosterCrDT.Merge(desktop, laptop, _t0.AddHours(1));
        RosterMergeResult laptopFirst = RosterCrDT.Merge(laptop, desktop, _t0.AddHours(1));

        desktopFirst.Merged.Roster.Find(alice)!.CiTokenGeneratedOn.ShouldBeNull();
        desktopFirst.Merged.Roster.Find(bob)!.CiTokenGeneratedOn.ShouldBe(day2);
        laptopFirst.Merged.Roster.Find(alice)!.CiTokenGeneratedOn.ShouldBeNull();
        laptopFirst.Merged.Roster.Find(bob)!.CiTokenGeneratedOn.ShouldBe(day2);
    }

    [Fact]
    public void AccountDeletionTombstoneDeletesEntryAndNewerReAddSupersedesTombstone()
    {
        AccountEmail alice = Email("alice@example.com");

        RosterSnapshot initial = Seed(Roster.Empty.With(new RosterEntry(alice, Alias: "v1")));

        RosterSnapshot laptopDeleted = Edit(initial, initial.Roster.Without(alice), _t0.AddMinutes(10), _laptop);

        RosterMergeResult afterDelete = RosterCrDT.Merge(initial, laptopDeleted, _t0.AddHours(1));
        afterDelete.Merged.Roster.Find(alice).ShouldBeNull();
        afterDelete.Merged.Metadata.Tombstones.ContainsKey(alice).ShouldBeTrue();

        RosterSnapshot desktopReAdded = Edit(afterDelete.Merged, afterDelete.Merged.Roster.With(new RosterEntry(alice, Alias: "v2")), _t0.AddMinutes(20), _desktop);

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
        RosterSnapshot baseline = Seed(Roster.Empty.With(new RosterEntry(alice, Notes: "keep-me", Paused: true)));

        RosterSnapshot cleared = Edit(baseline, baseline.Roster.With(baseline.Roster.Find(alice)! with { Notes = null, Paused = false }), _t0.AddMinutes(5), _laptop);

        RosterMergeResult merged = RosterCrDT.Merge(baseline, cleared, _t0.AddHours(1));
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

        RosterSnapshot baseline = Seed(Roster.Empty.With(new RosterEntry(alice)).With(new RosterEntry(bob)));

        RosterSnapshot peerA = Edit(baseline, baseline.Roster.With(baseline.Roster.Find(alice)!.ClaimingToken(_automations, day1, _t0.AddMinutes(1))), _t0.AddMinutes(1), _desktop);

        RosterSnapshot peerB = Edit(baseline, baseline.Roster.With(baseline.Roster.Find(bob)!.ClaimingToken(_automations, day2, _t0.AddMinutes(2))), _t0.AddMinutes(2), _laptop);

        RosterSnapshot peerCState = Edit(peerB, peerB.Roster.With(peerB.Roster.Find(bob)!.WithCiRoles([])), _t0.AddMinutes(3), peerC);

        RosterSnapshot abThenC = ShouldConvergeInEveryOrder(peerA, peerB, peerCState, now);

        abThenC.Roster.Find(alice)!.CiRoles.ShouldBeEmpty();
        abThenC.Roster.Find(bob)!.CiRoles.ShouldBeEmpty();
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

        RosterSnapshot baseline = Seed(Roster.Empty.With(new RosterEntry(alice)).With(new RosterEntry(bob)).With(new RosterEntry(carol)));

        RosterSnapshot sA = Edit(baseline, baseline.Roster.With(baseline.Roster.Find(alice)!.ClaimingToken(_automations, day, _t0.AddMinutes(1))), _t0.AddMinutes(1), _desktop);

        RosterSnapshot sB = Edit(baseline, baseline.Roster.With(baseline.Roster.Find(bob)!.ClaimingToken(_automations, day, _t0.AddMinutes(2))), _t0.AddMinutes(2), _laptop);

        RosterSnapshot sC = Edit(baseline, baseline.Roster.With(baseline.Roster.Find(carol)!.ClaimingToken(_automations, day, _t0.AddMinutes(3))), _t0.AddMinutes(3), peerC);

        RosterSnapshot abC = ShouldConvergeInEveryOrder(sA, sB, sC, now);

        abC.Roster.Find(alice)!.CiRoles.ShouldBeEmpty();
        abC.Roster.Find(bob)!.CiRoles.ShouldBeEmpty();
        abC.Roster.Find(carol)!.CiRoles.ShouldHaveSingleItem();
    }

    [Fact]
    public void DeleteThenReAddDoesNotResurrectStaleFieldsAndIsAssociativeAcrossThreePeers()
    {
        AccountEmail alice = Email("alice@example.com");
        DateOnly day = new(2026, 12, 1);
        DateTimeOffset now = _t0.AddHours(1);

        RosterSnapshot peerA = Seed(Roster.Empty.With(new RosterEntry(
            alice,
            Alias: "OldAlias",
            Browser: BrowserFamily.Chrome,
            BrowserProfileDirectory: "Profile 1",
            Paused: true,
            Notes: "OldNote").ClaimingToken(_automations, day, _t0)));

        RosterSnapshot peerC = Edit(peerA, peerA.Roster.Without(alice), _t0.AddMinutes(10), _laptop);

        RosterSnapshot peerB = Edit(peerC, peerC.Roster.With(new RosterEntry(alice)), _t0.AddMinutes(20), _laptop);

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
        ShouldConvergeInEveryOrder(peerAShared, peerB, peerC, now);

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

        RosterSnapshot baseline = Seed(Roster.Empty.With(new RosterEntry(alice)).With(new RosterEntry(bob)));

        RosterSnapshot sA = Edit(baseline, baseline.Roster.With(baseline.Roster.Find(alice)! with { CiTokenGeneratedOn = day1 }), _t0.AddMinutes(1), _desktop);

        RosterSnapshot sB = Edit(baseline, baseline.Roster.With(baseline.Roster.Find(bob)! with { CiTokenGeneratedOn = day2 }), _t0.AddMinutes(2), _laptop);

        RosterSnapshot sC = Edit(sB, sB.Roster.With(sB.Roster.Find(bob)! with { CiTokenGeneratedOn = null }), _t0.AddMinutes(3), peerC);

        RosterSnapshot abC = ShouldConvergeInEveryOrder(sA, sB, sC, now);

        abC.Roster.Find(alice)!.CiTokenGeneratedOn.ShouldBeNull();
        abC.Roster.Find(bob)!.CiTokenGeneratedOn.ShouldBeNull();

        RosterSnapshot withBoth = Edit(baseline, baseline.Roster
            .With(baseline.Roster.Find(alice)!.ClaimingToken(_automations, day1, _t0.AddMinutes(1)))
            .With(baseline.Roster.Find(bob)! with { CiTokenGeneratedOn = day2 }), _t0.AddMinutes(1), _desktop);

        RosterSnapshot aliceRoleRemoved = Edit(withBoth, withBoth.Roster.With(withBoth.Roster.Find(alice)!.WithCiRoles([])), _t0.AddMinutes(10), _laptop);

        RosterMergeResult merged = RosterCrDT.Merge(withBoth, aliceRoleRemoved, now);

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

        RosterSnapshot baseline = Seed(Roster.Empty.With(new RosterEntry(alice)).With(new RosterEntry(bob)));

        RosterSnapshot peerA = Edit(baseline, baseline.Roster.With(baseline.Roster.Find(alice)!.ClaimingToken(_automations, day1, _t0.AddMinutes(1))), _t0.AddMinutes(1), _desktop);

        RosterSnapshot peerB = Edit(baseline, baseline.Roster.With(baseline.Roster.Find(bob)!.ClaimingToken(_automations, day2, _t0.AddMinutes(2))), _t0.AddMinutes(2), _laptop);

        RosterSnapshot peerCState = Edit(peerB, peerB.Roster.Without(bob), _t0.AddMinutes(3), peerC);

        RosterSnapshot abThenC = ShouldConvergeInEveryOrder(peerA, peerB, peerCState, now);

        abThenC.Roster.Find(bob).ShouldBeNull();
        abThenC.Roster.Find(alice)!.CiRoles.ShouldBeEmpty();
        abThenC.Roster.Find(alice)!.CiTokenGeneratedOn.ShouldBeNull();
        abThenC.Metadata.Tombstones[bob].DeletedCiRoleHalves.ContainsKey(new CiRoleHalfKey(_automations, CiRoleHalf.Token)).ShouldBeTrue();

        RosterSnapshot peerCFromBase = Edit(baseline, baseline.Roster.Without(bob), _t0.AddMinutes(3), peerC);

        ShouldConvergeInEveryOrder(peerA, peerB, peerCFromBase, now);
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

        RosterSnapshot modernPeer = Edit(RosterSnapshot.Empty, Roster.Empty.With(new RosterEntry(bob).ClaimingToken(_automations, day2, _t0.AddMinutes(5))), _t0.AddMinutes(5), _laptop);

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

        RosterSnapshot baseline = Seed(Roster.Empty.With(new RosterEntry(alice)).With(new RosterEntry(bob)));

        RosterSnapshot peerA = Edit(baseline, baseline.Roster.With(baseline.Roster.Find(alice)!.ClaimingToken(_automations, day1, _t0.AddMinutes(1))), _t0.AddMinutes(1), _desktop);

        RosterSnapshot peerB = Edit(baseline, baseline.Roster.With(baseline.Roster.Find(bob)!.ClaimingToken(_automations, day2, _t0.AddMinutes(2))), _t0.AddMinutes(2), _laptop);

        RosterSnapshot deletedBob = Edit(baseline, baseline.Roster.Without(bob), _t0.AddMinutes(3), peerC);
        RosterSnapshot peerCState = Edit(deletedBob, deletedBob.Roster.With(new RosterEntry(bob, Alias: "Bob Reborn")), _t0.AddMinutes(4), peerC);

        RosterSnapshot abThenC = ShouldConvergeInEveryOrder(peerA, peerB, peerCState, now);

        abThenC.Roster.Find(alice)!.CiRoles.ShouldBeEmpty();
        abThenC.Roster.Find(alice)!.CiTokenGeneratedOn.ShouldBeNull();
        abThenC.Roster.Find(bob)!.Alias.ShouldBe("Bob Reborn");
        abThenC.Roster.Find(bob)!.CiRoles.ShouldBeEmpty();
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

        RosterSnapshot local = Seed(Roster.Empty.With(new RosterEntry(alice, Notes: "initial")).With(new RosterEntry(bob, Notes: "honest")));

        RosterSnapshot validAliasEdit = Edit(local, local.Roster.With(local.Roster.Find(bob)! with { Alias = "ValidAlias" }), _t0.AddMinutes(5), _laptop);

        RosterSnapshot skewedRemote = Edit(validAliasEdit, validAliasEdit.Roster
            .Without(alice)
            .With(validAliasEdit.Roster.Find(bob)!.ClaimingToken(_automations, futureDay, farFuture) with { Notes = "skewed-edit" })
            .With(new RosterEntry(charlie, Alias: "FutureAccount")), farFuture, _laptop);

        RosterMergeResult afterSkewed = RosterCrDT.Merge(local, skewedRemote, mergeNow);
        afterSkewed.Merged.Roster.Find(alice).ShouldNotBeNull("far-future remote tombstone must be rejected");
        afterSkewed.Merged.Metadata.Tombstones.ContainsKey(alice).ShouldBeFalse();
        afterSkewed.Merged.Roster.Find(bob)!.Alias.ShouldBe("ValidAlias", "in-window remote field edits on the same account must still merge");
        afterSkewed.Merged.Roster.Find(bob)!.Notes.ShouldBe("honest", "far-future remote field stamps must be rejected");
        afterSkewed.Merged.Roster.Find(bob)!.CiRoles.ShouldBeEmpty("far-future remote CI role claims must be rejected");
        afterSkewed.Merged.Roster.Find(bob)!.CiTokenGeneratedOn.ShouldBeNull();
        afterSkewed.Merged.Roster.Find(charlie).ShouldBeNull("far-future remote account creation must be rejected");

        DateTimeOffset legitDeleteAt = mergeNow.AddMinutes(1);
        RosterSnapshot legitDeleted = Edit(afterSkewed.Merged, afterSkewed.Merged.Roster.Without(alice), legitDeleteAt, _desktop);

        DateTimeOffset reAddAt = mergeNow.AddMinutes(2);
        RosterSnapshot reAdded = Edit(legitDeleted, legitDeleted.Roster
            .With(new RosterEntry(alice, Alias: "Recovered"))
            .With(legitDeleted.Roster.Find(bob)! with { Notes = "recovered-note" }), reAddAt, _desktop);

        RosterMergeResult resyncLater = RosterCrDT.Merge(reAdded, skewedRemote, reAddAt.AddMinutes(10));
        resyncLater.Merged.Roster.Find(alice)!.Alias.ShouldBe("Recovered");
        resyncLater.Merged.Metadata.Tombstones.ContainsKey(alice).ShouldBeFalse();
        resyncLater.Merged.Roster.Find(bob)!.Notes.ShouldBe("recovered-note");

        RosterMergeResult resyncNextDay = RosterCrDT.Merge(resyncLater.Merged, skewedRemote, reAddAt.AddDays(1));
        resyncNextDay.Merged.Roster.Find(alice)!.Alias.ShouldBe("Recovered");
        resyncNextDay.Merged.Roster.Find(bob)!.Notes.ShouldBe("recovered-note");

        DateTimeOffset withinSkew = mergeNow.AddMinutes(4);
        RosterSnapshot slightSkewDelete = Edit(local, local.Roster.Without(alice), withinSkew, _laptop);
        RosterMergeResult acceptedWithinSkew = RosterCrDT.Merge(local, slightSkewDelete, mergeNow);
        acceptedWithinSkew.Merged.Roster.Find(alice).ShouldBeNull();
        acceptedWithinSkew.Merged.Metadata.Tombstones[alice].DeletedAt.ShouldBe(withinSkew);
    }

    [Fact]
    public void MergePreservesMachineLocalAcknowledgeSharedBrowserProfile()
    {
        AccountEmail alice = Email("alice@example.com");
        AccountEmail bob = Email("bob@example.com");

        RosterEntry localAlice = new(alice, Alias: "Alice", Browser: BrowserFamily.Chrome, BrowserProfileDirectory: "Profile 1", AcknowledgeSharedBrowserProfile: true);
        RosterEntry localBob = new(bob, Alias: "Bob", Browser: BrowserFamily.Chrome, BrowserProfileDirectory: "Profile 1", AcknowledgeSharedBrowserProfile: false);
        RosterSnapshot local = Seed(Roster.Empty.With(localAlice).With(localBob));

        RosterEntry strippedAlice = RosterCrDT.StripMachineLocalFields(localAlice);
        strippedAlice.AcknowledgeSharedBrowserProfile.ShouldBeFalse();
        strippedAlice.Browser.ShouldBeNull();
        strippedAlice.BrowserProfileDirectory.ShouldBeNull();

        RosterSnapshot remote = Edit(
            local,
            local.Roster
                .With(localAlice with { Alias = "Alice Remote", AcknowledgeSharedBrowserProfile = false })
                .With(localBob with { Notes = "updated-remotely", AcknowledgeSharedBrowserProfile = true }),
            _t0.AddMinutes(5),
            _laptop);

        RosterMergeResult merged = RosterCrDT.Merge(local, remote, _t0.AddHours(1));
        RosterEntry mergedAlice = merged.Merged.Roster.Find(alice)!;
        mergedAlice.Alias.ShouldBe("Alice Remote");
        mergedAlice.Browser.ShouldBe(BrowserFamily.Chrome);
        mergedAlice.BrowserProfileDirectory.ShouldBe("Profile 1");
        mergedAlice.AcknowledgeSharedBrowserProfile.ShouldBeTrue();

        RosterEntry mergedBob = merged.Merged.Roster.Find(bob)!;
        mergedBob.Notes.ShouldBe("updated-remotely");
        mergedBob.AcknowledgeSharedBrowserProfile.ShouldBeFalse();
    }

    [Fact]
    public void MergeWithEmptyEntryMetadataReportsUnchangedAndOmitsEmptyEntries()
    {
        AccountEmail alice = Email("alice@example.com");
        AccountEmail bob = Email("bob@example.com");
        Roster roster = Roster.Empty
            .With(new RosterEntry(alice, Alias: "Alice", Notes: "legacy"))
            .With(new RosterEntry(bob, Alias: "Bob"));

        RosterSnapshot legacyLocal = new(roster, RosterSyncMetadata.Empty);
        RosterSnapshot legacyRemote = new(roster, RosterSyncMetadata.Empty);

        RosterMergeResult first = RosterCrDT.Merge(legacyLocal, legacyRemote, _t0);
        first.Changed.ShouldBeFalse();
        first.Merged.Metadata.Entries.ShouldBeEmpty();
        first.Merged.Metadata.IsEmpty.ShouldBeTrue();

        RosterSyncMetadata withExplicitEmpty = new(
            ImmutableDictionary<AccountEmail, RosterEntrySyncMetadata>.Empty.Add(alice, RosterEntrySyncMetadata.Empty),
            ImmutableDictionary<AccountEmail, AccountTombstone>.Empty);
        withExplicitEmpty.Equals(RosterSyncMetadata.Empty).ShouldBeTrue();
        RosterSyncMetadata.Empty.Equals(withExplicitEmpty).ShouldBeTrue();
        withExplicitEmpty.GetHashCode().ShouldBe(RosterSyncMetadata.Empty.GetHashCode());
        withExplicitEmpty.IsEmpty.ShouldBeTrue();

        RosterMergeResult repeat = RosterCrDT.Merge(new RosterSnapshot(roster, withExplicitEmpty), legacyRemote, _t0.AddSeconds(15));
        repeat.Changed.ShouldBeFalse();
        repeat.Merged.Metadata.Entries.ShouldBeEmpty();
    }
}
