using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

/// <summary>
/// The leader's coordinator against a scripted other side: L1's refusals, the
/// export gate of L3b, and every row of design 9.3's leader crash table. Each
/// fact is settled by what the store holds afterwards, because the return value
/// is only the coordinator's own account of what it did.
/// </summary>
public sealed class WslSwitchTests
{
    private const string Incoming = "b@example.com";
    private const string Outgoing = "a@example.com";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Task<RefreshTokenFingerprint?> FingerprintAtAsync(string path) =>
        CredentialFiles.ReadFingerprintAsync(path, Token);

    /// <summary>
    /// The board every hand-off fact starts from: this side live on its own
    /// account, the incoming account parked in the store, and the other side
    /// holding the outgoing one.
    /// </summary>
    private static async Task<RefreshTokenFingerprint> SetUpAsync(WslSwitchHarness harness)
    {
        await harness.WriteLeaderLiveAsync("w@example.com", "refresh-w", Token);
        return await harness.ParkedSlotAsync(Incoming, "refresh-b", Token);
    }

    [Fact]
    public async Task ASwitchOfTheOtherSideClaimsVerifiesCommitsAndParksTheOutgoingPair()
    {
        using WslSwitchHarness harness = new();
        RefreshTokenFingerprint incoming = await SetUpAsync(harness);
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.ToString() : string.Empty);
        result.Value.Now.ShouldBe(WslSwitchHarness.Email(Incoming));
        result.Value.ParkedAs.ShouldBe(WslSwitchHarness.Email(Outgoing));

        HolderRecord? record = await HolderRecordFile.ReadAsync(harness.FolderFor(Incoming), Token);
        record!.Side.ShouldBe(SideName.Wsl);
        record.Fingerprint.ShouldBe(incoming);
        File.Exists(harness.PairPath(Incoming)).ShouldBeFalse();

        (await FingerprintAtAsync(harness.PairPath(Outgoing))).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        File.Exists(harness.RecordPath(Outgoing)).ShouldBeFalse();
        JsonNode profile = JsonNode.Parse(await File.ReadAllTextAsync(
            Path.Combine(harness.FolderFor(Outgoing), ProfileFolderStore.ProfileFileName),
            Token))!;
        profile["emailAddress"]!.GetValue<string>().ShouldBe(Outgoing);

        harness.MailboxFiles().ShouldBeEmpty();
        File.Exists(harness.JournalPath).ShouldBeFalse();
    }

    [Fact]
    public async Task ASideThatHeldNothingSkipsTheExportGateAndStillCommits()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        harness.Side.OutgoingEmail = null;
        harness.Side.OutgoingRefreshToken = null;
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.ToString() : string.Empty);
        result.Value.ParkedAs.ShouldBeNull();
        harness.Side.Calls.ShouldBe(["Dashboard", "Import", "Commit"]);
        harness.MailboxFiles().ShouldBeEmpty();
        (await HolderRecordFile.ReadAsync(harness.FolderFor(Incoming), Token))!.Side.ShouldBe(SideName.Wsl);
        File.Exists(harness.JournalPath).ShouldBeFalse();
    }

    [Fact]
    public async Task AnImportThatWasAlreadyDoneSendsNoCommitAndStillParks()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        harness.Side.OnImport = async request =>
        {
            await harness.WriteExportAsync(Outgoing, "refresh-a", Token);
            StagedImportCredentialPairStore.DeleteIfPresent(harness.ClaimedPath(Incoming));
            return Result<ImportAnswer, string>.Success(
                new ImportAnswer(null, WslSwitchHarness.Email(Outgoing), true, harness.Side.Result()));
        };
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.ToString() : string.Empty);
        harness.Side.Calls.ShouldNotContain("Commit");
        (await FingerprintAtAsync(harness.PairPath(Outgoing))).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        (await HolderRecordFile.ReadAsync(harness.FolderFor(Incoming), Token))!.Side.ShouldBe(SideName.Wsl);
        File.Exists(harness.JournalPath).ShouldBeFalse();
    }

    [Fact]
    public async Task AnImportThatDoesNotAnswerLeavesTheJournalOpenAtClaimedWithNothingUnclaimed()
    {
        using WslSwitchHarness harness = new();
        RefreshTokenFingerprint incoming = await SetUpAsync(harness);
        harness.Side.OnImport = static _ =>
            Task.FromResult(Result<ImportAnswer, string>.Failure("the side did not answer within 60 s"));
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        result.Error.ShouldBe(SwitchRefusal.SideOffline);
        WslSwitchJournalEntry? open = await harness.Journal.ReadOpenAsync(Token);
        open!.StepReached.ShouldBe(WslSwitchStep.Claimed);
        (await FingerprintAtAsync(harness.ClaimedPath(Incoming))).ShouldBe(incoming);
        File.Exists(harness.PairPath(Incoming)).ShouldBeFalse();
        (await HolderRecordFile.ReadAsync(harness.FolderFor(Incoming), Token))!.Side.ShouldBe(SideName.Wsl);
    }

    [Fact]
    public async Task AResumptionWhoseSideAnswersNotImportedPutsTheClaimBackAndRefuses()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync("w@example.com", "refresh-w", Token);
        RefreshTokenFingerprint incoming = CredentialFiles.Pair("refresh-b").Fingerprint;
        await harness.ClaimBySideAsync(Incoming, "refresh-b", Token);
        await JournalAtAsync(harness, WslSwitchStep.ExportVerified, incoming);
        using WslSwitch coordinator = harness.Coordinator();

        WslReconciliation reconciled = await coordinator.ReconcileAsync(Token);

        reconciled.Outcome.ShouldContain(nameof(SwitchRefusal.PeerDidNotImport));
        harness.Side.Calls.ShouldBe(["Dashboard", "Status"]);
        (await FingerprintAtAsync(harness.PairPath(Incoming))).ShouldBe(incoming);
        File.Exists(harness.ClaimedPath(Incoming)).ShouldBeFalse();
        File.Exists(harness.RecordPath(Incoming)).ShouldBeFalse();
        File.Exists(harness.JournalPath).ShouldBeFalse();
    }

    [Fact]
    public async Task ACommitThatDoesNotAnswerAsksWhatHappenedAndUnclaimsOnlyOnADefiniteNotImported()
    {
        using WslSwitchHarness harness = new();
        RefreshTokenFingerprint incoming = await SetUpAsync(harness);
        harness.Side.OnCommit = static () =>
            Task.FromResult(Result<ImportResult, string>.Failure("the connection was reset"));
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        result.Error.ShouldBe(SwitchRefusal.PeerDidNotImport);
        harness.Side.Calls.ShouldContain("Status");
        (await FingerprintAtAsync(harness.PairPath(Incoming))).ShouldBe(incoming);
        File.Exists(harness.RecordPath(Incoming)).ShouldBeFalse();
        File.Exists(harness.JournalPath).ShouldBeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"claudeAiOauth":{"accessToken":"acc","refreshTok""")]
    [InlineData("not json at all")]
    public async Task AnExportWhoseBytesFailTheNativeGateAbortsAndUnclaims(string? exported)
    {
        using WslSwitchHarness harness = new();
        RefreshTokenFingerprint incoming = await SetUpAsync(harness);
        harness.Side.OnImport = async request =>
        {
            if (exported is not null)
            {
                await File.WriteAllTextAsync(request.ExportPath, exported, Token);
            }

            return Result<ImportAnswer, string>.Success(new ImportAnswer(
                CredentialFiles.Pair("refresh-a").Fingerprint,
                WslSwitchHarness.Email(Outgoing),
                false,
                null));
        };
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        await AssertGateRefusedAsync(harness, result, incoming);
    }

    [Fact]
    public async Task AnExportWhoseFingerprintIsNotTheOneTheSideNamedIsRefusedTheSameWay()
    {
        using WslSwitchHarness harness = new();
        RefreshTokenFingerprint incoming = await SetUpAsync(harness);
        harness.Side.OnImport = async request =>
        {
            await File.WriteAllTextAsync(request.ExportPath, CredentialFiles.Shape("refresh-someone-else").ToJsonString(), Token);
            return Result<ImportAnswer, string>.Success(new ImportAnswer(
                CredentialFiles.Pair("refresh-a").Fingerprint,
                WslSwitchHarness.Email(Outgoing),
                false,
                null));
        };
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SwitchRefusal.ExportNotVerified);
        await AssertGateRefusedAsync(harness, result, incoming);
    }

    private static async Task AssertGateRefusedAsync(
        WslSwitchHarness harness,
        Result<WslSwitchOutcome, SwitchRefusal> result,
        RefreshTokenFingerprint incoming)
    {
        result.Error.ShouldBe(SwitchRefusal.ExportNotVerified);
        harness.Side.Calls.ShouldContain("Abort");
        harness.Side.Calls.ShouldNotContain("Commit");
        (await FingerprintAtAsync(harness.PairPath(Incoming))).ShouldBe(incoming);
        File.Exists(harness.RecordPath(Incoming)).ShouldBeFalse();
        File.Exists(harness.JournalPath).ShouldBeFalse();
        (await CredentialFiles.FingerprintAsync(harness.LiveDirectory, Token)).ShouldBe(CredentialFiles.Pair("refresh-w").Fingerprint);
        File.Exists(harness.PairPath(Outgoing)).ShouldBeFalse();
    }

    [Fact]
    public async Task ARestartAtClaimedReIssuesTheImportAndFinishesTheHandOff()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync("w@example.com", "refresh-w", Token);
        RefreshTokenFingerprint incoming = CredentialFiles.Pair("refresh-b").Fingerprint;
        await harness.ClaimBySideAsync(Incoming, "refresh-b", Token);
        await JournalAtAsync(harness, WslSwitchStep.Claimed, incoming);
        using WslSwitch coordinator = harness.Coordinator();

        WslReconciliation reconciled = await coordinator.ReconcileAsync(Token);

        reconciled.Outcome.ShouldContain("finished from " + nameof(WslSwitchStep.Claimed));
        reconciled.Banner.ShouldBeNull();
        (await FingerprintAtAsync(harness.PairPath(Outgoing))).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        harness.MailboxFiles().ShouldBeEmpty();
        File.Exists(harness.JournalPath).ShouldBeFalse();
    }

    [Fact]
    public async Task ARestartAtExportVerifiedWhoseSideStillHoldsTheExportCommitsAndParks()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync("w@example.com", "refresh-w", Token);
        RefreshTokenFingerprint incoming = CredentialFiles.Pair("refresh-b").Fingerprint;
        await harness.ClaimBySideAsync(Incoming, "refresh-b", Token);
        await harness.WriteExportAsync(Outgoing, "refresh-a", Token);
        await JournalAtAsync(harness, WslSwitchStep.ExportVerified, incoming);
        harness.Side.Status = new ImportStatus(false, ImportStep.Exported, null, null, "the hold is still open");
        using WslSwitch coordinator = harness.Coordinator();

        WslReconciliation reconciled = await coordinator.ReconcileAsync(Token);

        reconciled.Outcome.ShouldContain("finished from " + nameof(WslSwitchStep.ExportVerified));
        harness.Side.Calls.ShouldContain("Commit");
        (await FingerprintAtAsync(harness.PairPath(Outgoing))).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        (await HolderRecordFile.ReadAsync(harness.FolderFor(Incoming), Token))!.Side.ShouldBe(SideName.Wsl);
        File.Exists(harness.JournalPath).ShouldBeFalse();
    }

    [Fact]
    public async Task TheLeaderCrashedAfterTheCommitResolvesForwardAndNeverUnclaims()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync("w@example.com", "refresh-w", Token);
        RefreshTokenFingerprint incoming = CredentialFiles.Pair("refresh-b").Fingerprint;
        await harness.ClaimBySideAsync(Incoming, "refresh-b", Token);
        StagedImportCredentialPairStore.DeleteIfPresent(harness.ClaimedPath(Incoming));
        await harness.WriteExportAsync(Outgoing, "refresh-a", Token);
        await harness.IdentifiedSlotAsync(Outgoing, Token);
        await JournalAtAsync(harness, WslSwitchStep.ExportVerified, incoming, withOutgoingAccount: true);
        harness.Side.Status = new ImportStatus(true, null, incoming, null, "imported: the live pair here is the one that was claimed");
        using WslSwitch coordinator = harness.Coordinator();

        WslReconciliation reconciled = await coordinator.ReconcileAsync(Token);

        reconciled.Outcome.ShouldContain("finished from " + nameof(WslSwitchStep.ExportVerified));
        harness.Side.Calls.ShouldBe(["Dashboard", "Status"]);
        (await FingerprintAtAsync(harness.PairPath(Outgoing))).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        (await HolderRecordFile.ReadAsync(harness.FolderFor(Incoming), Token))!.Side.ShouldBe(SideName.Wsl);
        File.Exists(harness.PairPath(Incoming)).ShouldBeFalse();
        harness.MailboxFiles().ShouldBeEmpty();
        File.Exists(harness.JournalPath).ShouldBeFalse();
    }

    [Fact]
    public async Task AnAccountThatHasOnlyEverLivedOnTheOtherSideGetsItsIdentityWhenItIsParkedBack()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync("w@example.com", "refresh-w", Token);
        RefreshTokenFingerprint incoming = CredentialFiles.Pair("refresh-b").Fingerprint;
        await harness.ClaimBySideAsync(Incoming, "refresh-b", Token);
        StagedImportCredentialPairStore.DeleteIfPresent(harness.ClaimedPath(Incoming));
        await harness.WriteExportAsync(Outgoing, "refresh-a", Token);
        await JournalAtAsync(harness, WslSwitchStep.ExportVerified, incoming, withOutgoingAccount: true);
        harness.Side.Status = new ImportStatus(true, null, incoming, null, "imported");
        using WslSwitch coordinator = harness.Coordinator();

        await coordinator.ReconcileAsync(Token);

        (await FingerprintAtAsync(harness.PairPath(Outgoing))).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        File.Exists(Path.Combine(harness.FolderFor(Outgoing), ProfileFolderStore.ProfileFileName)).ShouldBeTrue();
    }

    [Fact]
    public async Task TheClaimJournalsTheOutgoingAccountsBlockSoAParkNeverNeedsToAskForItAgain()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        harness.Side.OnImport = static _ => Task.FromResult(Result<ImportAnswer, string>.Failure("the side went away after the claim"));
        using WslSwitch coordinator = harness.Coordinator();

        await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        WslSwitchJournalEntry? open = await harness.Journal.ReadOpenAsync(Token);
        open.ShouldNotBeNull();
        open.StepReached.ShouldBe(WslSwitchStep.Claimed);
        open.OutgoingAccount.ShouldNotBeNull();
        open.OutgoingAccount["emailAddress"]!.GetValue<string>().ShouldBe(Outgoing);
    }

    [Fact]
    public async Task AnOutgoingAccountThatChangedSinceThePlanIsRefusedBeforeTheCommit()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        harness.Side.OnImport = async request =>
        {
            await File.WriteAllTextAsync(request.ExportPath, CredentialFiles.Shape("refresh-c").ToJsonString(), Token);
            return Result<ImportAnswer, string>.Success(new ImportAnswer(
                CredentialFiles.Pair("refresh-c").Fingerprint,
                WslSwitchHarness.Email("someone-else@example.com"),
                false,
                null));
        };
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        result.Error.ShouldBe(SwitchRefusal.ExportNotVerified);
        harness.Side.Calls.ShouldNotContain("Commit");
        harness.Side.Calls.ShouldContain("Abort");
        (await FingerprintAtAsync(harness.PairPath(Incoming))).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
        (await HolderRecordFile.ReadAsync(harness.FolderFor(Incoming), Token)).ShouldBeNull();
    }

    [Fact]
    public async Task TheFingerprintTheGateVerifiedIsTheOneTheJournalCarriesForward()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        RefreshTokenFingerprint rotated = CredentialFiles.Pair("refresh-a-rotated").Fingerprint;
        harness.Side.OnImport = async request =>
        {
            await File.WriteAllTextAsync(request.ExportPath, CredentialFiles.Shape("refresh-a-rotated").ToJsonString(), Token);
            return Result<ImportAnswer, string>.Success(new ImportAnswer(rotated, WslSwitchHarness.Email(Outgoing), false, null));
        };
        harness.Side.OnCommit = () => Task.FromResult(Result<ImportResult, string>.Failure("the answer was lost on the way back"));
        harness.Side.Status = new ImportStatus(false, ImportStep.Exported, null, null, "the hold is still open here");
        using WslSwitch coordinator = harness.Coordinator();

        await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        WslSwitchJournalEntry? open = await harness.Journal.ReadOpenAsync(Token);
        if (open is not null)
        {
            open.OutgoingFingerprint.ShouldBe(rotated);
        }
        else
        {
            (await FingerprintAtAsync(harness.PairPath(Outgoing))).ShouldBe(rotated);
        }
    }

    [Fact]
    public async Task ARestartAtImportedFinishesWhenTheParkItselfAlreadyRan()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync("w@example.com", "refresh-w", Token);
        RefreshTokenFingerprint incoming = CredentialFiles.Pair("refresh-b").Fingerprint;
        await harness.ClaimBySideAsync(Incoming, "refresh-b", Token);
        StagedImportCredentialPairStore.DeleteIfPresent(harness.ClaimedPath(Incoming));
        await harness.ParkedSlotAsync(Outgoing, "refresh-a", Token);
        await JournalAtAsync(harness, WslSwitchStep.Imported, incoming, withOutgoingAccount: true);
        using WslSwitch coordinator = harness.Coordinator();

        WslReconciliation reconciled = await coordinator.ReconcileAsync(Token);

        reconciled.Outcome.ShouldContain("was finished from " + nameof(WslSwitchStep.Imported));
        File.Exists(harness.JournalPath).ShouldBeFalse();
        (await FingerprintAtAsync(harness.PairPath(Outgoing))).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        (await HolderRecordFile.ReadAsync(harness.FolderFor(Outgoing), Token)).ShouldBeNull();
    }

    [Fact]
    public async Task AnIncompatibleSideIsLeftInTransitRatherThanResumedInto()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync("w@example.com", "refresh-w", Token);
        RefreshTokenFingerprint incoming = CredentialFiles.Pair("refresh-b").Fingerprint;
        await harness.ClaimBySideAsync(Incoming, "refresh-b", Token);
        await JournalAtAsync(harness, WslSwitchStep.Claimed, incoming, withOutgoingAccount: true);
        harness.Side.ProtocolVersion = Core.Fleet.ProtocolVersion.Current.Value + 1;
        using WslSwitch coordinator = harness.Coordinator();

        WslReconciliation reconciled = await coordinator.ReconcileAsync(Token);

        reconciled.Banner.ShouldNotBeNull();
        reconciled.Outcome.ShouldContain("incompatible");
        harness.Side.Calls.ShouldBe(["Dashboard"]);
        harness.MailboxFiles().Count.ShouldBe(1);
        (await HolderRecordFile.ReadAsync(harness.FolderFor(Incoming), Token))!.Side.ShouldBe(SideName.Wsl);
    }

    [Fact]
    public async Task AClaimWithNoJournalAtAllIsPutBackOnlyOnceTheSideSaysItNeverImportedIt()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync("w@example.com", "refresh-w", Token);
        await harness.ClaimBySideAsync(Incoming, "refresh-b", Token);
        using WslSwitch coordinator = harness.Coordinator();

        WslReconciliation reconciled = await coordinator.ReconcileAsync(Token);

        reconciled.Outcome.ShouldContain("no journal was put back");
        harness.Side.Calls.ShouldContain("Status");
        (await FingerprintAtAsync(harness.PairPath(Incoming))).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
        (await HolderRecordFile.ReadAsync(harness.FolderFor(Incoming), Token)).ShouldBeNull();
        harness.MailboxFiles().ShouldBeEmpty();
    }

    [Fact]
    public async Task AClaimWithNoJournalIsLeftAloneWhenThatSideSaysItDidImportIt()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync("w@example.com", "refresh-w", Token);
        await harness.ClaimBySideAsync(Incoming, "refresh-b", Token);
        harness.Side.Status = new ImportStatus(true, null, CredentialFiles.Pair("refresh-b").Fingerprint, null, "imported");
        using WslSwitch coordinator = harness.Coordinator();

        await coordinator.ReconcileAsync(Token);

        harness.MailboxFiles().Count.ShouldBe(1);
        File.Exists(harness.PairPath(Incoming)).ShouldBeFalse();
    }

    [Fact]
    public async Task AnExportWithNoJournalIsParkedBackIntoTheSlotItsNameGives()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync("w@example.com", "refresh-w", Token);
        await harness.IdentifiedSlotAsync(Outgoing, Token);
        await harness.WriteExportAsync(Outgoing, "refresh-a", Token);
        using WslSwitch coordinator = harness.Coordinator();

        WslReconciliation reconciled = await coordinator.ReconcileAsync(Token);

        reconciled.Outcome.ShouldContain("was parked back into its slot");
        (await FingerprintAtAsync(harness.PairPath(Outgoing))).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        harness.MailboxFiles().ShouldBeEmpty();
    }

    [Fact]
    public async Task AnExportWithNoJournalIsLeftWhereItIsWhenTheSlotAlreadyHoldsAPair()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync("w@example.com", "refresh-w", Token);
        await harness.ParkedSlotAsync(Outgoing, "refresh-a2", Token);
        await harness.WriteExportAsync(Outgoing, "refresh-a", Token);
        using WslSwitch coordinator = harness.Coordinator();

        WslReconciliation reconciled = await coordinator.ReconcileAsync(Token);

        reconciled.Outcome.ShouldContain("could not be parked");
        (await FingerprintAtAsync(harness.PairPath(Outgoing))).ShouldBe(CredentialFiles.Pair("refresh-a2").Fingerprint);
        harness.MailboxFiles().Count.ShouldBe(1);
    }

    [Fact]
    public async Task ARestartAtImportedParksTheExportWithoutAskingTheSideAnything()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync("w@example.com", "refresh-w", Token);
        RefreshTokenFingerprint incoming = CredentialFiles.Pair("refresh-b").Fingerprint;
        await harness.ClaimBySideAsync(Incoming, "refresh-b", Token);
        StagedImportCredentialPairStore.DeleteIfPresent(harness.ClaimedPath(Incoming));
        await harness.WriteExportAsync(Outgoing, "refresh-a", Token);
        await JournalAtAsync(harness, WslSwitchStep.Imported, incoming, withOutgoingAccount: true);
        using WslSwitch coordinator = harness.Coordinator();

        WslReconciliation reconciled = await coordinator.ReconcileAsync(Token);

        reconciled.Outcome.ShouldContain("finished from " + nameof(WslSwitchStep.Imported));
        harness.Side.Calls.ShouldBeEmpty();
        (await FingerprintAtAsync(harness.PairPath(Outgoing))).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        File.Exists(Path.Combine(harness.FolderFor(Outgoing), ProfileFolderStore.ProfileFileName)).ShouldBeTrue();
        File.Exists(harness.JournalPath).ShouldBeFalse();
    }

    [Fact]
    public async Task ARestartAtParkedOnlyClearsTheJournal()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync("w@example.com", "refresh-w", Token);
        RefreshTokenFingerprint incoming = CredentialFiles.Pair("refresh-b").Fingerprint;
        await harness.IdentifiedSlotAsync(Incoming, Token);
        await HolderRecordFile.WriteAsync(
            harness.FolderFor(Incoming),
            new HolderRecord(SideName.Wsl, incoming, harness.Clock.GetUtcNow()),
            Token);
        await harness.ParkedSlotAsync(Outgoing, "refresh-a", Token);
        await JournalAtAsync(harness, WslSwitchStep.Parked, incoming, withOutgoingAccount: true);
        using WslSwitch coordinator = harness.Coordinator();

        WslReconciliation reconciled = await coordinator.ReconcileAsync(Token);

        reconciled.Outcome.ShouldContain("finished from " + nameof(WslSwitchStep.Parked));
        harness.Side.Calls.ShouldBeEmpty();
        File.Exists(harness.JournalPath).ShouldBeFalse();
        (await FingerprintAtAsync(harness.PairPath(Outgoing))).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        (await HolderRecordFile.ReadAsync(harness.FolderFor(Incoming), Token))!.Side.ShouldBe(SideName.Wsl);
    }

    [Theory]
    [InlineData(WslSwitchStep.Claimed)]
    [InlineData(WslSwitchStep.ExportVerified)]
    public async Task AnOfflineSideLeavesBothTheClaimAndTheRecordAloneAndReportsInTransit(WslSwitchStep reached)
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync("w@example.com", "refresh-w", Token);
        RefreshTokenFingerprint incoming = CredentialFiles.Pair("refresh-b").Fingerprint;
        await harness.ClaimBySideAsync(Incoming, "refresh-b", Token);
        if (reached is WslSwitchStep.ExportVerified)
        {
            await harness.WriteExportAsync(Outgoing, "refresh-a", Token);
        }

        await JournalAtAsync(harness, reached, incoming);
        harness.Side.DashboardError = "the distribution is not running";
        using WslSwitch coordinator = harness.Coordinator();

        WslReconciliation reconciled = await coordinator.ReconcileAsync(Token);

        reconciled.Banner.ShouldNotBeNull().ShouldContain("in transit");
        harness.Side.Calls.ShouldBe(["Dashboard"]);
        (await FingerprintAtAsync(harness.ClaimedPath(Incoming))).ShouldBe(incoming);
        (await HolderRecordFile.ReadAsync(harness.FolderFor(Incoming), Token))!.Side.ShouldBe(SideName.Wsl);
        (await harness.Journal.ReadOpenAsync(Token))!.StepReached.ShouldBe(reached);
    }

    [Fact]
    public async Task NothingButTheNativeExportReadSitsBetweenTheExportedAnswerAndTheCommit()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.ToString() : string.Empty);
        harness.Side.Calls.ShouldBe(["Dashboard", "Import", "Commit"]);
    }

    [Fact]
    public async Task ASwitchOfASideWithNoPeerConfiguredIsRefusedAsOffline()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        using WslSwitch coordinator = harness.Coordinator(withPeer: false);

        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        result.Error.ShouldBe(SwitchRefusal.SideOffline);
        harness.Side.Calls.ShouldBeEmpty();
        (await FingerprintAtAsync(harness.PairPath(Incoming))).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
    }

    [Fact]
    public async Task ASwitchOfASideWhoseDashboardCannotBeReadIsRefusedAsOffline()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        harness.Side.DashboardError = "connection refused";
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        result.Error.ShouldBe(SwitchRefusal.SideOffline);
        harness.Side.Calls.ShouldBe(["Dashboard"]);
        harness.MailboxFiles().ShouldBeEmpty();
    }

    [Fact]
    public async Task ASideThatDoesNotAnswerReadsAsOfflineWithItsReason()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        harness.Side.DashboardError = "connection refused";
        using WslSwitch coordinator = harness.Coordinator();

        WslSideState state = await coordinator.ReadSideAsync(SideName.Wsl, Token);

        state.ShouldBe(new WslSideState(SideName.Wsl, Online: false, null, "offline: connection refused", CanStart: false));
    }

    [Fact]
    public async Task ASwitchThatCannotTakeTheMutationGateIsRefusedAndClaimsNothing()
    {
        using WslSwitchHarness harness = new();
        RefreshTokenFingerprint incoming = await SetUpAsync(harness);
        using WslSwitch coordinator = harness.Coordinator();
        using (await harness.Gate.AcquireAsync(TimeSpan.Zero, Token))
        {
            Result<WslSwitchOutcome, SwitchRefusal> refused =
                await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

            refused.IsFailure.ShouldBeTrue();
            refused.Error.ShouldBe(SwitchRefusal.MutationInProgress);
        }

        harness.Side.Calls.ShouldBe(["Dashboard"]);
        File.Exists(harness.JournalPath).ShouldBeFalse();
        (await FingerprintAtAsync(harness.PairPath(Incoming))).ShouldBe(incoming);

        using IDisposable free = await harness.Gate.AcquireAsync(TimeSpan.Zero, Token);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    public async Task ASideReportingAnIncompatibleProtocolVersionIsRefusedAsOfflineAndSentNoImport(int protocolVersion)
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        harness.Side.ProtocolVersion = protocolVersion;
        using WslSwitch coordinator = harness.Coordinator();

        WslSideState state = await coordinator.ReadSideAsync(SideName.Wsl, Token);
        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        state.Online.ShouldBeFalse();
        state.Detail.ShouldStartWith("incompatible: ");
        result.Error.ShouldBe(SwitchRefusal.SideOffline);
        harness.Side.Calls.ShouldBe(["Dashboard", "Dashboard"]);
        (await FingerprintAtAsync(harness.PairPath(Incoming))).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
        harness.MailboxFiles().ShouldBeEmpty();
    }

    [Fact]
    public async Task ACompatibleProtocolWithDifferentAppVersionSucceedsAndSurfacesNonBlockingDrift()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        harness.Side.Version = "0.0.0-older-patch";
        harness.Side.ProtocolVersion = Core.Fleet.ProtocolVersion.Current.Value;
        using WslSwitch coordinator = harness.Coordinator();

        WslSideState state = await coordinator.ReadSideAsync(SideName.Wsl, Token);
        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        state.Online.ShouldBeTrue();
        state.VersionDrift.ShouldNotBeNull();
        state.VersionDrift.ShouldContain("0.0.0-older-patch");
        state.Detail.ShouldContain("version drift");
        result.IsSuccess.ShouldBeTrue();
        result.Value.Now.ShouldBe(WslSwitchHarness.Email(Incoming));
    }

    [Fact]
    public async Task ALegacyPeerOmittingProtocolVersionIsRefusedAsIncompatible()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        harness.Side.ProtocolVersion = null;
        using WslSwitch coordinator = harness.Coordinator();

        WslSideState state = await coordinator.ReadSideAsync(SideName.Wsl, Token);
        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        state.Online.ShouldBeFalse();
        state.Detail.ShouldStartWith("incompatible: ");
        result.Error.ShouldBe(SwitchRefusal.SideOffline);
        harness.MailboxFiles().ShouldBeEmpty();
    }

    [Fact]
    public async Task ASwitchToTheAccountThatSideAlreadyHoldsIsRefused()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        harness.Side.OutgoingEmail = Incoming;
        harness.Side.OutgoingRefreshToken = "refresh-b";
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        result.Error.ShouldBe(SwitchRefusal.AlreadyOnTarget);
        harness.MailboxFiles().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"forceLoginOrgUUID":"org-uuid"}""", SwitchRefusal.SwitchingBlockedByManagedPolicy)]
    [InlineData("{ invalid json", SwitchRefusal.ManagedPolicyUnreadable)]
    public async Task ASwitchUnderABlockingManagedPolicyIsRefused(string managedSettings, SwitchRefusal expected)
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        await File.WriteAllTextAsync(Path.Combine(harness.Root, "managed-settings.json"), managedSettings, Token);
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        result.Error.ShouldBe(expected);
        harness.MailboxFiles().ShouldBeEmpty();
    }

    [Fact]
    public async Task ASwitchToASlotThisSideHoldsIsRefusedAsHeldByTheOtherSide()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync(Incoming, "refresh-b", Token);
        await harness.IdentifiedSlotAsync(Incoming, Token);
        await HolderRecordFile.WriteAsync(
            harness.FolderFor(Incoming),
            new HolderRecord(SideName.Windows, CredentialFiles.Pair("refresh-b").Fingerprint, harness.Clock.GetUtcNow()),
            Token);
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        result.Error.ShouldBe(SwitchRefusal.NoFreeSessionFamily);
        harness.MailboxFiles().ShouldBeEmpty();
    }

    [Fact]
    public async Task ASwitchToASlotWithAFileInTheMailboxIsRefusedAsInTransit()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        Directory.CreateDirectory(harness.Mailbox);
        await File.WriteAllTextAsync(harness.ClaimedPath(Incoming), string.Empty, Token);
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        result.Error.ShouldBe(SwitchRefusal.SlotInTransit);
        (await FingerprintAtAsync(harness.PairPath(Incoming))).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
    }

    [Fact]
    public async Task ASwitchToALoginTheTokenEndpointRejectedIsRefusedAsExpired()
    {
        using WslSwitchHarness harness = new();
        RefreshTokenFingerprint incoming = await SetUpAsync(harness);
        harness.Quota.RecordLoginDead(WslSwitchHarness.Email(Incoming), incoming);
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        result.Error.ShouldBe(SwitchRefusal.TargetLoginExpired);
        (await FingerprintAtAsync(harness.PairPath(Incoming))).ShouldBe(incoming);
        File.Exists(harness.JournalPath).ShouldBeFalse();
        harness.Side.Calls.ShouldBe(["Dashboard"]);
    }

    [Fact]
    public async Task ADeadPairInTheOutgoingSlotIsQuarantinedAndTheSidesNewLoginIsParkedInItsPlace()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        RefreshTokenFingerprint dead = await harness.ParkedSlotAsync(Outgoing, "refresh-dead", Token);
        harness.Quota.RecordLoginDead(WslSwitchHarness.Email(Outgoing), dead);
        harness.Side.OutgoingRefreshToken = "refresh-relogin";
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.ToString() : string.Empty);
        result.Value.ParkedAs.ShouldBe(WslSwitchHarness.Email(Outgoing));
        (await FingerprintAtAsync(harness.PairPath(Outgoing))).ShouldBe(CredentialFiles.Pair("refresh-relogin").Fingerprint);
        string quarantined = Path.Combine(
            harness.Options.SupersededQuarantineDirectory,
            Outgoing + "-" + dead.Sha256Hex[..12] + WslSwitch.DeadLoginSuffix,
            FileSystemCredentialPairStore.FileName);
        (await FingerprintAtAsync(quarantined)).ShouldBe(dead);
        File.Exists(harness.JournalPath).ShouldBeFalse();
    }

    [Fact]
    public async Task APairMarkedOnlyByUnexplainedBadRequestsIsNotSetAside()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        RefreshTokenFingerprint parked = await harness.ParkedSlotAsync(Outgoing, "refresh-maybe", Token);
        harness.Quota.RecordLoginDead(WslSwitchHarness.Email(Outgoing), parked, harness.Clock.GetUtcNow().AddHours(6));
        harness.Side.OutgoingRefreshToken = "refresh-relogin";
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        result.Error.ShouldBe(SwitchRefusal.SideLiveAccountAmbiguous);
        (await FingerprintAtAsync(harness.PairPath(Outgoing))).ShouldBe(parked);
        Directory.Exists(harness.Options.SupersededQuarantineDirectory).ShouldBeFalse();
    }

    [Fact]
    public async Task ASwitchToAPairMarkedByUnexplainedBadRequestsIsRefusedUntilTheMarkLapses()
    {
        using WslSwitchHarness harness = new();
        RefreshTokenFingerprint incoming = await SetUpAsync(harness);
        harness.Quota.RecordLoginDead(WslSwitchHarness.Email(Incoming), incoming, harness.Clock.GetUtcNow().AddHours(6));
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> refused =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        refused.Error.ShouldBe(SwitchRefusal.TargetLoginExpired);

        harness.Clock.Advance(TimeSpan.FromHours(6));
        Result<WslSwitchOutcome, SwitchRefusal> allowed =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        allowed.IsSuccess.ShouldBeTrue(allowed.IsFailure ? allowed.Error.ToString() : string.Empty);
    }

    [Fact]
    public async Task ALivePairInTheOutgoingSlotBesideAnUnknownSidePairIsStillRefusedAsAmbiguous()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        RefreshTokenFingerprint parked = await harness.ParkedSlotAsync(Outgoing, "refresh-parked", Token);
        harness.Quota.RecordLoginDead(WslSwitchHarness.Email(Outgoing), CredentialFiles.Pair("refresh-older").Fingerprint);
        harness.Side.OutgoingRefreshToken = "refresh-relogin";
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        result.Error.ShouldBe(SwitchRefusal.SideLiveAccountAmbiguous);
        (await FingerprintAtAsync(harness.PairPath(Outgoing))).ShouldBe(parked);
        Directory.Exists(harness.Options.SupersededQuarantineDirectory).ShouldBeFalse();
        File.Exists(harness.JournalPath).ShouldBeFalse();
    }

    [Fact]
    public async Task ASwitchToASlotWithNoPairIsRefusedForWantOfCredentials()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync("w@example.com", "refresh-w", Token);
        await harness.IdentifiedSlotAsync(Incoming, Token);
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        result.Error.ShouldBe(SwitchRefusal.TargetHasNoCredentials);
        harness.MailboxFiles().ShouldBeEmpty();
    }

    /// <summary>
    /// The 2026-10-02 incident. The other side imported g, then a session that
    /// predated the import wrote its older block back, so its state file names
    /// h, whose own slot here still holds h's parked pair. Its live pair is the
    /// one this store handed it for g, as g's holder record says. Trusting the
    /// name refused every switch with LiveIdentityUnverified; the pair settles
    /// it, and the stale block the commit hands back never lands in g's slot.
    /// </summary>
    [Fact]
    public async Task AStaleNameOnTheOtherSideIsOverruledByTheHolderRecordItsPairMatches()
    {
        const string Held = "g@example.com";
        const string StaleName = "h@example.com";
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        RefreshTokenFingerprint parkedStale = await harness.ParkedSlotAsync(StaleName, "refresh-h", Token);
        await harness.IdentifiedSlotAsync(Held, Token);
        await HolderRecordFile.WriteAsync(
            harness.FolderFor(Held),
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-g").Fingerprint, harness.Clock.GetUtcNow()),
            Token);
        harness.Side.OutgoingEmail = StaleName;
        harness.Side.OutgoingRefreshToken = "refresh-g";
        harness.Side.OnImport = async request =>
        {
            await File.WriteAllTextAsync(request.ExportPath, CredentialFiles.Shape("refresh-g").ToJsonString(), Token);
            return Result<ImportAnswer, string>.Success(new ImportAnswer(
                CredentialFiles.Pair("refresh-g").Fingerprint, WslSwitchHarness.Email(Held), false, null));
        };
        using WslSwitch coordinator = harness.Coordinator();

        (await coordinator.ReadSideAsync(SideName.Wsl, Token)).LiveAccount.ShouldBe(WslSwitchHarness.Email(Held));
        Result<WslSwitchOutcome, SwitchRefusal> result =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Incoming), quarantineForeignFamily: false, Token);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.ToString() : string.Empty);
        result.Value.ParkedAs.ShouldBe(WslSwitchHarness.Email(Held));
        (await FingerprintAtAsync(harness.PairPath(Held))).ShouldBe(CredentialFiles.Pair("refresh-g").Fingerprint);
        (await FingerprintAtAsync(harness.PairPath(StaleName))).ShouldBe(parkedStale, "the stale name's own parked pair is untouched");
        JsonNode profile = JsonNode.Parse(await File.ReadAllTextAsync(
            Path.Combine(harness.FolderFor(Held), ProfileFolderStore.ProfileFileName),
            Token))!;
        profile["emailAddress"]!.GetValue<string>().ShouldBe(Held);
    }

    /// <summary>The journal as the step named would have left it, written by hand for a restart.</summary>
    private static Task JournalAtAsync(
        WslSwitchHarness harness,
        WslSwitchStep step,
        RefreshTokenFingerprint incoming,
        bool withOutgoingAccount = false) =>
        harness.Journal.WriteAsync(
            new WslSwitchJournalEntry(
                SideName.Wsl,
                WslSwitchHarness.Email(Incoming),
                incoming,
                harness.FolderFor(Incoming),
                WslSwitchHarness.Email(Outgoing),
                CredentialFiles.Pair("refresh-a").Fingerprint,
                harness.FolderFor(Outgoing),
                step,
                harness.Clock.GetUtcNow(),
                withOutgoingAccount ? WslSwitchHarness.AccountJson(Outgoing) : null),
            TestContext.Current.CancellationToken);
}
