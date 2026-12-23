using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Adapters;

public sealed class SessionFamilyStoreTests : IDisposable
{
    private readonly string _root;
    private readonly string _liveDir;
    private readonly string _profilesRoot;
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

    public SessionFamilyStoreTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ccar-session-family-tests", Guid.NewGuid().ToString("N"));
        _liveDir = Path.Combine(_root, "live");
        _profilesRoot = Path.Combine(_root, "profiles");
        Directory.CreateDirectory(_liveDir);
        Directory.CreateDirectory(_profilesRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task PruneLoginResidueNeverDeletesSessionsDirectory()
    {
        ProfileFolderStore profiles = new(_profilesRoot, NullLogger<ProfileFolderStore>.Instance);
        AccountEmail email = AccountEmail.Parse("alice@example.com").Value;
        ParkedProfile folder = await profiles.EnsureFolderAsync(email, TestContext.Current.CancellationToken);
        await profiles.WriteProfileAsync(folder.FolderPath, OAuthAccountBlock.FromJson(AppFactory.AccountJson("alice@example.com")), TestContext.Current.CancellationToken);
        await CredentialFiles.WriteAsync(folder.FolderPath, "refresh-primary", TestContext.Current.CancellationToken);

        string s2Folder = SessionFamilyStore.SlotPathFor(folder.FolderPath, SessionFamilyId.Parse("s2").Value);
        Directory.CreateDirectory(s2Folder);
        await CredentialFiles.WriteAsync(s2Folder, "refresh-s2", TestContext.Current.CancellationToken);

        string residueFile = Path.Combine(folder.FolderPath, "login-residue.tmp");
        await File.WriteAllTextAsync(residueFile, "junk", TestContext.Current.CancellationToken);
        string residueDir = Path.Combine(folder.FolderPath, "debug-cache");
        Directory.CreateDirectory(residueDir);
        await File.WriteAllTextAsync(Path.Combine(residueDir, "log.txt"), "junk", TestContext.Current.CancellationToken);

        await profiles.PruneLoginResidueAsync(folder.FolderPath, TestContext.Current.CancellationToken);

        File.Exists(residueFile).ShouldBeFalse();
        Directory.Exists(residueDir).ShouldBeFalse();
        File.Exists(Path.Combine(s2Folder, CredentialFiles.FileName)).ShouldBeTrue();
        (await CredentialFiles.FingerprintAsync(s2Folder, TestContext.Current.CancellationToken))
            .ShouldBe(CredentialFiles.Pair("refresh-s2").Fingerprint);
    }

    [Fact]
    public async Task HolderRecordJsonRoundTripsSessionFamilyAndReadsLegacyRecordsAsDefault()
    {
        string folder = Path.Combine(_profilesRoot, "alice@example.com");
        Directory.CreateDirectory(folder);
        RefreshTokenFingerprint fp = CredentialFiles.Pair("refresh-a").Fingerprint;
        DateTimeOffset since = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

        JsonObject legacyJson = new()
        {
            ["side"] = "wsl",
            ["fingerprint"] = fp.Sha256Hex,
            ["since"] = since.ToString("O"),
        };
        await File.WriteAllTextAsync(HolderRecordFile.PathIn(folder), legacyJson.ToJsonString(), TestContext.Current.CancellationToken);

        HolderRecord? legacy = await HolderRecordFile.ReadAsync(folder, TestContext.Current.CancellationToken);
        legacy.ShouldNotBeNull();
        legacy.SessionFamily.ShouldBeNull();
        legacy.EffectiveSessionFamily.ShouldBe(SessionFamilyId.Default);

        SessionFamilyId s2 = SessionFamilyId.Parse("s2").Value;
        await HolderRecordFile.WriteAsync(folder, new HolderRecord(SideName.Windows, fp, since, SessionFamily: s2), TestContext.Current.CancellationToken);
        HolderRecord? roundTripped = await HolderRecordFile.ReadAsync(folder, TestContext.Current.CancellationToken);
        roundTripped.ShouldNotBeNull();
        roundTripped.SessionFamily.ShouldBe(s2);
        roundTripped.EffectiveSessionFamily.ShouldBe(s2);
    }

    [Fact]
    public void ProfileOrSessionSlotValidatesPrimaryAndSecondarySlotsAndRejectsInvalidPaths()
    {
        string accountFolder = Path.Combine(_profilesRoot, "alice@example.com");
        string s2Folder = Path.Combine(accountFolder, "sessions", "s2");
        string defaultUnderSessions = Path.Combine(accountFolder, "sessions", "default");
        string otherNested = Path.Combine(accountFolder, "other", "s2");

        DirectoryLinks.ProfileOrSessionSlot(_profilesRoot, accountFolder).IsSuccess.ShouldBeTrue();
        DirectoryLinks.ProfileOrSessionSlot(_profilesRoot, s2Folder).IsSuccess.ShouldBeTrue();
        DirectoryLinks.ProfileOrSessionSlot(_profilesRoot, defaultUnderSessions).IsFailure.ShouldBeTrue();
        DirectoryLinks.ProfileOrSessionSlot(_profilesRoot, otherNested).IsFailure.ShouldBeTrue();
        DirectoryLinks.ProfileOrSessionSlot(_profilesRoot, Path.Combine(_profilesRoot, "..", "outside")).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task CredentialPairStoreMovesAndMailboxesSecondarySessionSlotsWithoutCollidingWithPrimary()
    {
        FileSystemCredentialPairStore store = new(_liveDir, _profilesRoot, _clock);
        string accountFolder = Path.Combine(_profilesRoot, "alice@example.com");
        string s2Folder = SessionFamilyStore.SlotPathFor(accountFolder, SessionFamilyId.Parse("s2").Value);
        Directory.CreateDirectory(s2Folder);
        await CredentialFiles.WriteAsync(s2Folder, "refresh-s2", TestContext.Current.CancellationToken);

        string claimed = await store.ClaimToMailboxAsync(s2Folder, SideName.Wsl, TestContext.Current.CancellationToken);
        Path.GetFileName(claimed).ShouldBe("alice@example.com~s2.credentials.json");
        File.Exists(Path.Combine(s2Folder, CredentialFiles.FileName)).ShouldBeFalse();

        SessionFamilyStore.TryResolveMailboxSlot(
            _profilesRoot,
            Path.GetFileName(claimed),
            out string resolvedSlot,
            out AccountEmail resolvedEmail,
            out bool isExport).ShouldBeTrue();
        resolvedSlot.ShouldBe(s2Folder);
        resolvedEmail.Value.ShouldBe("alice@example.com");
        isExport.ShouldBeFalse();

        await store.UnclaimFromMailboxAsync(s2Folder, SideName.Wsl, TestContext.Current.CancellationToken);
        File.Exists(Path.Combine(s2Folder, CredentialFiles.FileName)).ShouldBeTrue();

        await store.MoveParkedToLiveAsync(s2Folder, TestContext.Current.CancellationToken);
        (await CredentialFiles.FingerprintAsync(_liveDir, TestContext.Current.CancellationToken))
            .ShouldBe(CredentialFiles.Pair("refresh-s2").Fingerprint);

        await store.MoveLiveToParkedAsync(s2Folder, TestContext.Current.CancellationToken);
        (await CredentialFiles.FingerprintAsync(s2Folder, TestContext.Current.CancellationToken))
            .ShouldBe(CredentialFiles.Pair("refresh-s2").Fingerprint);
    }

    public static bool OnUnix => !OperatingSystem.IsWindows();

    [Fact(SkipUnless = nameof(OnUnix), Skip = "Directory symbolic links need no privilege on Unix")]
    public void ProfileOrSessionSlotRejectsSymlinkedSessionsDirectoryAndAccountFolderPointingAtAnotherAccount()
    {
        string aliceFolder = Path.Combine(_profilesRoot, "alice@example.com");
        string bobFolder = Path.Combine(_profilesRoot, "bob@example.com");
        string bobSessions = Path.Combine(bobFolder, "sessions");
        string bobS2 = Path.Combine(bobSessions, "s2");
        Directory.CreateDirectory(aliceFolder);
        Directory.CreateDirectory(bobS2);

        string aliceSessionsLink = Path.Combine(aliceFolder, "sessions");
        Directory.CreateSymbolicLink(aliceSessionsLink, bobSessions);
        DirectoryLinks.ProfileOrSessionSlot(_profilesRoot, Path.Combine(aliceSessionsLink, "s2")).IsFailure.ShouldBeTrue();

        string carolLink = Path.Combine(_profilesRoot, "carol@example.com");
        Directory.CreateSymbolicLink(carolLink, bobFolder);
        DirectoryLinks.ProfileOrSessionSlot(_profilesRoot, Path.Combine(carolLink, "sessions", "s2")).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task CollectKnownFingerprintsScansTransitExportsAndSecondarySupersededRecords()
    {
        SessionFamilyStore store = new(_profilesRoot);
        AccountEmail alice = AccountEmail.Parse("alice@example.com").Value;
        SessionFamilyId s2 = SessionFamilyId.Parse("s2").Value;
        string s2Folder = store.SlotPathFor(alice, s2);
        Directory.CreateDirectory(s2Folder);

        RefreshTokenFingerprint supersededFp = CredentialFiles.Pair("refresh-alice-s2-superseded").Fingerprint;
        await SupersededFamilyFile.WriteAsync(
            s2Folder,
            new HolderRecord(SideName.Wsl, supersededFp, _clock.GetUtcNow(), SessionFamily: s2),
            TestContext.Current.CancellationToken);

        string transitDir = Path.Combine(_profilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, "wsl");
        Directory.CreateDirectory(transitDir);
        string exportPath = Path.Combine(
            transitDir,
            FileSystemCredentialPairStore.ClaimedFileName("alice@example.com~s2") + FileSystemCredentialPairStore.IncomingSuffix);
        await File.WriteAllTextAsync(
            exportPath,
            CredentialFiles.Shape("refresh-alice-s2-in-transit-rotated").ToJsonString(),
            TestContext.Current.CancellationToken);

        HashSet<RefreshTokenFingerprint> known = await store.CollectKnownFingerprintsAsync(
            alice, livePair: null, pairs: null, TestContext.Current.CancellationToken);

        known.ShouldContain(supersededFp);
        known.ShouldContain(CredentialFiles.Pair("refresh-alice-s2-in-transit-rotated").Fingerprint);
    }

    [Fact]
    public async Task MoveStagedCredentialAndDeleteIdleFamilyRefuseHeldOrInTransitSlots()
    {
        SessionFamilyStore store = new(_profilesRoot);
        AccountEmail alice = AccountEmail.Parse("alice@example.com").Value;
        SessionFamilyId s2 = SessionFamilyId.Parse("s2").Value;
        SessionFamilyId s3 = SessionFamilyId.Parse("s3").Value;
        string accountFolder = Path.Combine(_profilesRoot, "alice@example.com");
        string s2Folder = store.SlotPathFor(alice, s2);
        string s3Folder = store.SlotPathFor(alice, s3);
        Directory.CreateDirectory(s2Folder);
        Directory.CreateDirectory(s3Folder);

        await HolderRecordFile.WriteAsync(
            s2Folder,
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-s2-held").Fingerprint, _clock.GetUtcNow(), SessionFamily: s2),
            TestContext.Current.CancellationToken);

        string staging = store.CreateLoginStagingFolder(alice, s2, LoginSessionId.New());
        await CredentialFiles.WriteAsync(staging, "refresh-staged", TestContext.Current.CancellationToken);

        Result<string, string> heldMove = await store.MoveStagedCredentialToFamilyAsync(
            staging, accountFolder, s2, TestContext.Current.CancellationToken);
        heldMove.IsFailure.ShouldBeTrue();
        store.DeleteIdleFamily(accountFolder, s2).IsFailure.ShouldBeTrue();

        string transitDir = Path.Combine(_profilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, "wsl");
        Directory.CreateDirectory(transitDir);
        string transitPath = Path.Combine(transitDir, FileSystemCredentialPairStore.ClaimedFileName("alice@example.com~s3"));
        await File.WriteAllTextAsync(transitPath, CredentialFiles.Shape("refresh-s3-transit").ToJsonString(), TestContext.Current.CancellationToken);

        Result<string, string> transitMove = await store.MoveStagedCredentialToFamilyAsync(
            staging, accountFolder, s3, TestContext.Current.CancellationToken);
        transitMove.IsFailure.ShouldBeTrue();
        store.DeleteIdleFamily(accountFolder, s3).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task FindingASlotForASideSkipsRecordsNamingAnotherSideOrMachine()
    {
        MachineId desktop = MachineId.Parse("desktop-01").Value;
        MachineId laptop = MachineId.Parse("laptop-01").Value;
        string accountFolder = Path.Combine(_profilesRoot, "alice@example.com");
        string slot = SessionFamilyStore.SlotPathFor(accountFolder, SessionFamilyId.Parse("s2").Value);
        Directory.CreateDirectory(slot);
        HolderRecord record = new(SideName.Wsl, CredentialFiles.Pair("refresh-s2").Fingerprint, _clock.GetUtcNow(), desktop);

        await HolderRecordFile.WriteAsync(slot, record, TestContext.Current.CancellationToken);
        (await FindAsync(SideName.Wsl, desktop)).ShouldBe(slot);
        (await FindAsync(SideName.Windows, desktop)).ShouldBeNull();
        (await FindAsync(SideName.Wsl, laptop)).ShouldBeNull();

        await HolderRecordFile.DeleteAsync(slot, TestContext.Current.CancellationToken);
        await SupersededFamilyFile.WriteAsync(slot, record, TestContext.Current.CancellationToken);
        (await FindAsync(SideName.Wsl, desktop)).ShouldBe(slot);
        (await FindAsync(SideName.Windows, desktop)).ShouldBeNull();
        (await FindAsync(SideName.Wsl, laptop)).ShouldBeNull();

        Task<string?> FindAsync(SideName side, MachineId localMachine) => SessionFamilyStore.FindHeldOrSupersededSlotForSideAsync(
            accountFolder, side, fingerprint: null, localMachine, TestContext.Current.CancellationToken);
    }

    [Fact]
    public void SlotPathsMapBackToTheirAccountFolderFamilyAndKey()
    {
        string accountFolder = Path.Combine(_profilesRoot, "alice@example.com");
        string s2Folder = Path.Combine(accountFolder, "sessions", "s2");
        string otherNested = Path.Combine(accountFolder, "other", "s2");
        string outside = Path.Combine(_root, "outside");

        SessionFamilyStore.AccountFolderFor(_profilesRoot, accountFolder + Path.DirectorySeparatorChar).ShouldBe(accountFolder);
        SessionFamilyStore.AccountFolderFor(_profilesRoot, s2Folder).ShouldBe(accountFolder);
        SessionFamilyStore.AccountFolderFor(_profilesRoot, outside).ShouldBe(outside);
        SessionFamilyStore.AccountFolderFor(_profilesRoot, _profilesRoot).ShouldBe(_profilesRoot);
        SessionFamilyStore.FamilyIdFor(_profilesRoot, s2Folder).Value.ShouldBe("s2");
        SessionFamilyStore.FamilyIdFor(_profilesRoot, otherNested).IsDefault.ShouldBeTrue();
        SessionFamilyStore.FamilyIdFor(_profilesRoot, outside).IsDefault.ShouldBeTrue();
        SessionFamilyStore.SlotKey(_profilesRoot, accountFolder).ShouldBe("alice@example.com");
        SessionFamilyStore.SlotKey(_profilesRoot, s2Folder).ShouldBe("alice@example.com~s2");
    }

    [Fact]
    public async Task AFingerprintMatchOutranksAnEarlierSlotThatOnlyNamesTheSide()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        string accountFolder = Path.Combine(_profilesRoot, "alice@example.com");
        string s2Folder = Path.Combine(accountFolder, "sessions", "s2");
        string s3Folder = Path.Combine(accountFolder, "sessions", "s3");
        RefreshTokenFingerprint wanted = CredentialFiles.Pair("refresh-s3").Fingerprint;
        HolderRecord sideOnly = new(SideName.Wsl, CredentialFiles.Pair("refresh-other").Fingerprint, _clock.GetUtcNow());
        HolderRecord exact = sideOnly with { Fingerprint = wanted };
        MachineId local = MachineId.Parse("desktop-01").Value;

        await SupersededFamilyFile.WriteAsync(s2Folder, sideOnly, token);
        await SupersededFamilyFile.WriteAsync(s3Folder, exact, token);
        (await SessionFamilyStore.FindHeldSlotForSideAsync(accountFolder, SideName.Wsl, wanted, localMachine: null, token)).ShouldBeNull();
        (await SessionFamilyStore.FindHeldOrSupersededSlotForSideAsync(accountFolder, SideName.Wsl, wanted, localMachine: null, token)).ShouldBe(s3Folder);
        (await SessionFamilyStore.FindHeldOrSupersededSlotForSideAsync(accountFolder, SideName.Wsl, fingerprint: null, localMachine: null, token)).ShouldBe(s2Folder);

        await HolderRecordFile.WriteAsync(accountFolder, exact with { Machine = MachineId.Parse("laptop-01").Value }, token);
        await HolderRecordFile.WriteAsync(s2Folder, sideOnly, token);
        await HolderRecordFile.WriteAsync(s3Folder, exact, token);
        (await SessionFamilyStore.FindHeldSlotForSideAsync(accountFolder, SideName.Wsl, wanted, local, token)).ShouldBe(s3Folder);
        (await SessionFamilyStore.FindHeldOrSupersededSlotForSideAsync(accountFolder, SideName.Wsl, fingerprint: null, local, token)).ShouldBe(s2Folder);

        await CredentialFiles.WriteAsync(s3Folder, "refresh-s3", token);
        (await SessionFamilyStore.FindHeldSlotForSideAsync(accountFolder, SideName.Wsl, wanted, local, token)).ShouldBe(s2Folder);
        (await SessionFamilyStore.FindHeldSlotForSideAsync(accountFolder, SideName.Windows, wanted, local, token)).ShouldBeNull();
    }

    [Fact]
    public void BothSlotChecksRefuseWithTheSameTextForTheSameLinkProblem()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "Creating symbolic links needs a privilege on Windows.");
        string aliceFolder = Path.Combine(_profilesRoot, "alice@example.com");
        Directory.CreateDirectory(aliceFolder);
        string rootLink = Path.Combine(_root, "root-link");
        Directory.CreateSymbolicLink(rootLink, _profilesRoot);
        string folderLink = Path.Combine(_profilesRoot, "bob@example.com");
        Directory.CreateSymbolicLink(folderLink, aliceFolder);
        string dangling = Path.Combine(_root, "dangling");
        Directory.CreateSymbolicLink(dangling, Path.Combine(_root, "missing"));

        const string rootIsALink = "The profiles root is a junction or symbolic link; credentials are not stored through one.";
        DirectoryLinks.DirectChild(rootLink, aliceFolder).Error.ShouldBe(rootIsALink);
        DirectoryLinks.ProfileOrSessionSlot(rootLink, aliceFolder).Error.ShouldBe(rootIsALink);

        const string folderIsALink = "A profile folder is a junction or symbolic link; credentials are not stored through one.";
        DirectoryLinks.DirectChild(_profilesRoot, folderLink).Error.ShouldBe(folderIsALink);
        DirectoryLinks.ProfileOrSessionSlot(_profilesRoot, folderLink).Error.ShouldBe(folderIsALink);

        const string rootTargetMissing = "The profiles root has a junction or symbolic link whose target is missing.";
        DirectoryLinks.DirectChild(Path.Combine(dangling, "profiles"), aliceFolder).Error.ShouldBe(rootTargetMissing);
        DirectoryLinks.ProfileOrSessionSlot(Path.Combine(dangling, "profiles"), aliceFolder).Error.ShouldBe(rootTargetMissing);

        const string folderTargetMissing = "A profile folder has a junction or symbolic link whose target is missing.";
        DirectoryLinks.DirectChild(_profilesRoot, Path.Combine(dangling, "alice")).Error.ShouldBe(folderTargetMissing);
        DirectoryLinks.ProfileOrSessionSlot(_profilesRoot, Path.Combine(dangling, "alice")).Error.ShouldBe(folderTargetMissing);

        string outside = Path.Combine(_root, "outside");
        DirectoryLinks.DirectChild(_profilesRoot, outside).Error.ShouldBe("A profile folder must sit directly under the profiles root.");
        DirectoryLinks.ProfileOrSessionSlot(_profilesRoot, outside).Error.ShouldBe("A profile folder must sit under the profiles root.");
    }

    [Fact]
    public async Task AFamilyInUseIsRefusedWithTheReasonByBothTheMoveAndTheDelete()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        SessionFamilyStore store = new(_profilesRoot);
        SessionFamilyId s2 = SessionFamilyId.Parse("s2").Value;
        string accountFolder = Path.Combine(_profilesRoot, "alice@example.com");
        string s2Folder = SessionFamilyStore.SlotPathFor(accountFolder, s2);
        string staging = Path.Combine(_root, "staging");
        await CredentialFiles.WriteAsync(staging, "refresh-staged", token);
        string transitFolder = Path.Combine(_profilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, "wsl");
        Directory.CreateDirectory(transitFolder);
        await File.WriteAllTextAsync(Path.Combine(transitFolder, FileSystemCredentialPairStore.ClaimedFileName("alice@example.com~s2")), "{}", token);
        await HolderRecordFile.WriteAsync(s2Folder, new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-held").Fingerprint, _clock.GetUtcNow()), token);

        (await store.MoveStagedCredentialToFamilyAsync(staging, accountFolder, s2, token)).Error.ShouldBe("Session family s2 is currently held by a target.");
        store.DeleteIdleFamily(accountFolder, s2).Error.ShouldBe("Session family s2 is currently held by a target.");

        await HolderRecordFile.DeleteAsync(s2Folder, token);
        (await store.MoveStagedCredentialToFamilyAsync(staging, accountFolder, s2, token)).Error.ShouldBe("Session family s2 has a credential hand-off in transit.");
        store.DeleteIdleFamily(accountFolder, s2).Error.ShouldBe("Session family s2 has a credential hand-off in transit.");
    }
}
