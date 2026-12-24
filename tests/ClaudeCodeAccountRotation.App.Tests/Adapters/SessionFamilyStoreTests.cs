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
    private static readonly SessionFamilyId _s2 = SessionFamilyId.Parse("s2").Value;

    private readonly string _root;
    private readonly string _liveDir;
    private readonly string _profilesRoot;
    private readonly string _aliceFolder;
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

    public SessionFamilyStoreTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ccar-session-family-tests", Guid.NewGuid().ToString("N"));
        _liveDir = Path.Combine(_root, "live");
        _profilesRoot = Path.Combine(_root, "profiles");
        _aliceFolder = Path.Combine(_profilesRoot, "alice@example.com");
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

    private async Task WriteTransitAsync(string claimedFileName, string content)
    {
        string transitDirectory = Path.Combine(_profilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, "wsl");
        Directory.CreateDirectory(transitDirectory);
        await File.WriteAllTextAsync(Path.Combine(transitDirectory, claimedFileName), content, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PruneLoginResidueNeverDeletesSessionsDirectory()
    {
        ProfileFolderStore profiles = new(_profilesRoot, NullLogger<ProfileFolderStore>.Instance);
        AccountEmail email = AccountEmail.Parse("alice@example.com").Value;
        ParkedProfile folder = await profiles.EnsureFolderAsync(email, TestContext.Current.CancellationToken);
        await profiles.WriteProfileAsync(folder.FolderPath, OAuthAccountBlock.FromJson(AppFactory.AccountJson("alice@example.com")), TestContext.Current.CancellationToken);
        await CredentialFiles.WriteAsync(folder.FolderPath, "refresh-primary", TestContext.Current.CancellationToken);

        string s2Folder = SessionFamilyStore.SlotPathFor(folder.FolderPath, _s2);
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
        Directory.CreateDirectory(_aliceFolder);
        RefreshTokenFingerprint fp = CredentialFiles.Pair("refresh-a").Fingerprint;
        DateTimeOffset since = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

        JsonObject legacyJson = new()
        {
            ["side"] = "wsl",
            ["fingerprint"] = fp.Sha256Hex,
            ["since"] = since.ToString("O"),
        };
        await File.WriteAllTextAsync(HolderRecordFile.PathIn(_aliceFolder), legacyJson.ToJsonString(), TestContext.Current.CancellationToken);

        HolderRecord? legacy = await HolderRecordFile.ReadAsync(_aliceFolder, TestContext.Current.CancellationToken);
        legacy.ShouldNotBeNull();
        legacy.SessionFamily.ShouldBeNull();
        legacy.EffectiveSessionFamily.ShouldBe(SessionFamilyId.Default);

        await HolderRecordFile.WriteAsync(_aliceFolder, new HolderRecord(SideName.Windows, fp, since, SessionFamily: _s2), TestContext.Current.CancellationToken);
        HolderRecord? roundTripped = await HolderRecordFile.ReadAsync(_aliceFolder, TestContext.Current.CancellationToken);
        roundTripped.ShouldNotBeNull();
        roundTripped.SessionFamily.ShouldBe(_s2);
        roundTripped.EffectiveSessionFamily.ShouldBe(_s2);
    }

    [Fact]
    public void ProfileOrSessionSlotValidatesPrimaryAndSecondarySlotsAndRejectsInvalidPaths()
    {
        string s2Folder = Path.Combine(_aliceFolder, "sessions", "s2");
        string defaultUnderSessions = Path.Combine(_aliceFolder, "sessions", "default");
        string otherNested = Path.Combine(_aliceFolder, "other", "s2");

        DirectoryLinks.ProfileOrSessionSlot(_profilesRoot, _aliceFolder).IsSuccess.ShouldBeTrue();
        DirectoryLinks.ProfileOrSessionSlot(_profilesRoot, s2Folder).IsSuccess.ShouldBeTrue();
        DirectoryLinks.ProfileOrSessionSlot(_profilesRoot, defaultUnderSessions).IsFailure.ShouldBeTrue();
        DirectoryLinks.ProfileOrSessionSlot(_profilesRoot, otherNested).IsFailure.ShouldBeTrue();
        DirectoryLinks.ProfileOrSessionSlot(_profilesRoot, Path.Combine(_profilesRoot, "..", "outside")).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task CredentialPairStoreMovesAndMailboxesSecondarySessionSlotsWithoutCollidingWithPrimary()
    {
        FileSystemCredentialPairStore store = new(_liveDir, _profilesRoot, _clock);
        string s2Folder = SessionFamilyStore.SlotPathFor(_aliceFolder, _s2);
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
        string bobFolder = Path.Combine(_profilesRoot, "bob@example.com");
        string bobSessions = Path.Combine(bobFolder, "sessions");
        string bobS2 = Path.Combine(bobSessions, "s2");
        Directory.CreateDirectory(_aliceFolder);
        Directory.CreateDirectory(bobS2);

        string aliceSessionsLink = Path.Combine(_aliceFolder, "sessions");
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
        string s2Folder = store.SlotPathFor(alice, _s2);

        RefreshTokenFingerprint supersededFp = CredentialFiles.Pair("refresh-alice-s2-superseded").Fingerprint;
        await SupersededFamilyFile.WriteAsync(
            s2Folder,
            new HolderRecord(SideName.Wsl, supersededFp, _clock.GetUtcNow(), SessionFamily: _s2),
            TestContext.Current.CancellationToken);

        await WriteTransitAsync(
            FileSystemCredentialPairStore.ClaimedFileName("alice@example.com~s2") + FileSystemCredentialPairStore.IncomingSuffix,
            CredentialFiles.Shape("refresh-alice-s2-in-transit-rotated").ToJsonString());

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
        SessionFamilyId s3 = SessionFamilyId.Parse("s3").Value;
        string s2Folder = store.SlotPathFor(alice, _s2);
        string s3Folder = store.SlotPathFor(alice, s3);
        Directory.CreateDirectory(s3Folder);

        await HolderRecordFile.WriteAsync(
            s2Folder,
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-s2-held").Fingerprint, _clock.GetUtcNow(), SessionFamily: _s2),
            TestContext.Current.CancellationToken);

        string staging = store.CreateLoginStagingFolder(alice, _s2, LoginSessionId.New());
        await CredentialFiles.WriteAsync(staging, "refresh-staged", TestContext.Current.CancellationToken);

        Result<string, string> heldMove = await store.MoveStagedCredentialToFamilyAsync(
            staging, _aliceFolder, _s2, TestContext.Current.CancellationToken);
        heldMove.IsFailure.ShouldBeTrue();
        store.DeleteIdleFamily(_aliceFolder, _s2).IsFailure.ShouldBeTrue();

        await WriteTransitAsync(FileSystemCredentialPairStore.ClaimedFileName("alice@example.com~s3"), CredentialFiles.Shape("refresh-s3-transit").ToJsonString());

        Result<string, string> transitMove = await store.MoveStagedCredentialToFamilyAsync(
            staging, _aliceFolder, s3, TestContext.Current.CancellationToken);
        transitMove.IsFailure.ShouldBeTrue();
        store.DeleteIdleFamily(_aliceFolder, s3).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task FindingASlotForASideSkipsRecordsNamingAnotherSideOrMachine()
    {
        MachineId desktop = MachineId.Parse("desktop-01").Value;
        MachineId laptop = MachineId.Parse("laptop-01").Value;
        string slot = SessionFamilyStore.SlotPathFor(_aliceFolder, _s2);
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
            _aliceFolder, side, fingerprint: null, localMachine, TestContext.Current.CancellationToken);
    }

    [Fact]
    public void SlotPathsMapBackToTheirAccountFolderFamilyAndKey()
    {
        string s2Folder = Path.Combine(_aliceFolder, "sessions", "s2");
        string otherNested = Path.Combine(_aliceFolder, "other", "s2");
        string outside = Path.Combine(_root, "outside");

        SessionFamilyStore.AccountFolderFor(_profilesRoot, _aliceFolder + Path.DirectorySeparatorChar).ShouldBe(_aliceFolder);
        SessionFamilyStore.AccountFolderFor(_profilesRoot, s2Folder).ShouldBe(_aliceFolder);
        SessionFamilyStore.AccountFolderFor(_profilesRoot, outside).ShouldBe(outside);
        SessionFamilyStore.AccountFolderFor(_profilesRoot, _profilesRoot).ShouldBe(_profilesRoot);
        SessionFamilyStore.FamilyIdFor(_profilesRoot, s2Folder).Value.ShouldBe("s2");
        SessionFamilyStore.FamilyIdFor(_profilesRoot, otherNested).IsDefault.ShouldBeTrue();
        SessionFamilyStore.FamilyIdFor(_profilesRoot, outside).IsDefault.ShouldBeTrue();
        SessionFamilyStore.SlotKey(_profilesRoot, _aliceFolder).ShouldBe("alice@example.com");
        SessionFamilyStore.SlotKey(_profilesRoot, s2Folder).ShouldBe("alice@example.com~s2");
    }

    [Fact]
    public async Task AFingerprintMatchOutranksAnEarlierSlotThatOnlyNamesTheSide()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        string s2Folder = Path.Combine(_aliceFolder, "sessions", "s2");
        string s3Folder = Path.Combine(_aliceFolder, "sessions", "s3");
        RefreshTokenFingerprint wanted = CredentialFiles.Pair("refresh-s3").Fingerprint;
        HolderRecord sideOnly = new(SideName.Wsl, CredentialFiles.Pair("refresh-other").Fingerprint, _clock.GetUtcNow());
        HolderRecord exact = sideOnly with { Fingerprint = wanted };
        MachineId local = MachineId.Parse("desktop-01").Value;

        await SupersededFamilyFile.WriteAsync(s2Folder, sideOnly, token);
        await SupersededFamilyFile.WriteAsync(s3Folder, exact, token);
        (await SessionFamilyStore.FindHeldSlotForSideAsync(_aliceFolder, SideName.Wsl, wanted, localMachine: null, token)).ShouldBeNull();
        (await SessionFamilyStore.FindHeldOrSupersededSlotForSideAsync(_aliceFolder, SideName.Wsl, wanted, localMachine: null, token)).ShouldBe(s3Folder);
        (await SessionFamilyStore.FindHeldOrSupersededSlotForSideAsync(_aliceFolder, SideName.Wsl, fingerprint: null, localMachine: null, token)).ShouldBe(s2Folder);

        await HolderRecordFile.WriteAsync(_aliceFolder, exact with { Machine = MachineId.Parse("laptop-01").Value }, token);
        await HolderRecordFile.WriteAsync(s2Folder, sideOnly, token);
        await HolderRecordFile.WriteAsync(s3Folder, exact, token);
        (await SessionFamilyStore.FindHeldSlotForSideAsync(_aliceFolder, SideName.Wsl, wanted, local, token)).ShouldBe(s3Folder);
        (await SessionFamilyStore.FindHeldOrSupersededSlotForSideAsync(_aliceFolder, SideName.Wsl, fingerprint: null, local, token)).ShouldBe(s2Folder);

        await CredentialFiles.WriteAsync(s3Folder, "refresh-s3", token);
        (await SessionFamilyStore.FindHeldSlotForSideAsync(_aliceFolder, SideName.Wsl, wanted, local, token)).ShouldBe(s2Folder);
        (await SessionFamilyStore.FindHeldSlotForSideAsync(_aliceFolder, SideName.Windows, wanted, local, token)).ShouldBeNull();
    }

    [Fact]
    public void BothSlotChecksRefuseWithTheSameTextForTheSameLinkProblem()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "Creating symbolic links needs a privilege on Windows.");
        Directory.CreateDirectory(_aliceFolder);
        string rootLink = Path.Combine(_root, "root-link");
        Directory.CreateSymbolicLink(rootLink, _profilesRoot);
        string folderLink = Path.Combine(_profilesRoot, "bob@example.com");
        Directory.CreateSymbolicLink(folderLink, _aliceFolder);
        string dangling = Path.Combine(_root, "dangling");
        Directory.CreateSymbolicLink(dangling, Path.Combine(_root, "missing"));

        const string rootIsALink = "The profiles root is a junction or symbolic link; credentials are not stored through one.";
        DirectoryLinks.DirectChild(rootLink, _aliceFolder).Error.ShouldBe(rootIsALink);
        DirectoryLinks.ProfileOrSessionSlot(rootLink, _aliceFolder).Error.ShouldBe(rootIsALink);

        const string folderIsALink = "A profile folder is a junction or symbolic link; credentials are not stored through one.";
        DirectoryLinks.DirectChild(_profilesRoot, folderLink).Error.ShouldBe(folderIsALink);
        DirectoryLinks.ProfileOrSessionSlot(_profilesRoot, folderLink).Error.ShouldBe(folderIsALink);

        const string rootTargetMissing = "The profiles root has a junction or symbolic link whose target is missing.";
        DirectoryLinks.DirectChild(Path.Combine(dangling, "profiles"), _aliceFolder).Error.ShouldBe(rootTargetMissing);
        DirectoryLinks.ProfileOrSessionSlot(Path.Combine(dangling, "profiles"), _aliceFolder).Error.ShouldBe(rootTargetMissing);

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
        string s2Folder = SessionFamilyStore.SlotPathFor(_aliceFolder, _s2);
        string staging = Path.Combine(_root, "staging");
        await CredentialFiles.WriteAsync(staging, "refresh-staged", token);
        await WriteTransitAsync(FileSystemCredentialPairStore.ClaimedFileName("alice@example.com~s2"), "{}");
        await HolderRecordFile.WriteAsync(s2Folder, new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-held").Fingerprint, _clock.GetUtcNow()), token);

        (await store.MoveStagedCredentialToFamilyAsync(staging, _aliceFolder, _s2, token)).Error.ShouldBe("Session family s2 is currently held by a target.");
        store.DeleteIdleFamily(_aliceFolder, _s2).Error.ShouldBe("Session family s2 is currently held by a target.");

        await HolderRecordFile.DeleteAsync(s2Folder, token);
        (await store.MoveStagedCredentialToFamilyAsync(staging, _aliceFolder, _s2, token)).Error.ShouldBe("Session family s2 has a credential hand-off in transit.");
        store.DeleteIdleFamily(_aliceFolder, _s2).Error.ShouldBe("Session family s2 has a credential hand-off in transit.");
    }
}
