using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

public sealed class WslReleaseTests
{
    private const string Held = "a@example.com";
    private const string Other = "b@example.com";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Task<RefreshTokenFingerprint?> FingerprintAtAsync(string path) =>
        CredentialFiles.ReadFingerprintAsync(path, Token);

    private static async Task<RefreshTokenFingerprint> SetUpAsync(WslSwitchHarness harness)
    {
        await harness.WriteLeaderLiveAsync("w@example.com", "refresh-w", Token);
        await harness.HeldSlotAsync(Held, SideName.Wsl, "refresh-a", Token);
        return CredentialFiles.Pair("refresh-a").Fingerprint;
    }

    private static Task<Result<WslSwitchOutcome, SwitchRefusal>> ReleaseAsync(WslSwitch coordinator, bool quarantineForeignFamily = false) =>
        coordinator.ReleaseAsync(SideName.Wsl, quarantineForeignFamily, Token);

    [Fact]
    public async Task AReleaseVerifiesTheExportCommitsAndParksTheReturningPair()
    {
        using WslSwitchHarness harness = new();
        RefreshTokenFingerprint held = await SetUpAsync(harness);
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result = await ReleaseAsync(coordinator);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.ToString() : string.Empty);
        result.Value.Now.ShouldBeNull();
        result.Value.ParkedAs.ShouldBe(WslSwitchHarness.Email(Held));
        (await FingerprintAtAsync(harness.PairPath(Held))).ShouldBe(held);
        File.Exists(harness.RecordPath(Held)).ShouldBeFalse();
        (await harness.ProfileEmailAsync(Held, Token)).ShouldBe(Held);
        harness.MailboxFiles().ShouldBeEmpty();
        File.Exists(harness.JournalPath).ShouldBeFalse();
    }

    [Fact]
    public async Task AReleaseWhoseAnswerNamesARotatedFingerprintParksThatFingerprint()
    {
        using WslSwitchHarness harness = new();
        RefreshTokenFingerprint planned = await SetUpAsync(harness);
        RefreshTokenFingerprint rotated = CredentialFiles.Pair("refresh-a-rotated").Fingerprint;
        planned.ShouldNotBe(rotated);
        harness.Side.OnImport = async request =>
        {
            request.Fingerprint.ShouldBe(planned);
            await File.WriteAllTextAsync(request.ExportPath, CredentialFiles.Shape("refresh-a-rotated").ToJsonString(), Token);
            return Result<ImportAnswer, string>.Success(new ImportAnswer(rotated, WslSwitchHarness.Email(Held), false, null));
        };
        harness.Side.OnCommit = async () =>
        {
            WslSwitchJournalEntry? open = await harness.Journal.ReadOpenAsync(Token);
            open.ShouldNotBeNull();
            open.StepReached.ShouldBe(WslSwitchStep.ExportVerified);
            open.OutgoingFingerprint.ShouldBe(rotated);
            File.Exists(harness.ExportPath(Held)).ShouldBeTrue();
            (await FingerprintAtAsync(harness.ExportPath(Held))).ShouldBe(rotated);
            return Result<ImportResult, string>.Success(new ImportResult(
                WslSwitchHarness.Email(Held),
                rotated,
                WslSwitchHarness.AccountJson(Held),
                false));
        };
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result = await ReleaseAsync(coordinator);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.ToString() : string.Empty);
        result.Value.ParkedAs.ShouldBe(WslSwitchHarness.Email(Held));
        (await FingerprintAtAsync(harness.PairPath(Held))).ShouldBe(rotated);
        File.Exists(harness.RecordPath(Held)).ShouldBeFalse();
        File.Exists(harness.ExportPath(Held)).ShouldBeFalse();
        harness.MailboxFiles().ShouldBeEmpty();
        File.Exists(harness.JournalPath).ShouldBeFalse();
        (await HolderRecordFile.ReadAsync(harness.FolderFor(Held), Token)).ShouldBeNull();
    }

    [Fact]
    public async Task AReleaseClaimsNothingAndTakesNoPairOutOfAnySlot()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        await harness.ParkedSlotAsync(Other, "refresh-b", Token);
        using WslSwitch coordinator = harness.Coordinator();

        await ReleaseAsync(coordinator);

        (await FingerprintAtAsync(harness.PairPath(Other))).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
        File.Exists(harness.RecordPath(Other)).ShouldBeFalse();
        harness.Side.Calls.ShouldBe(["Dashboard", "Import", "Commit"]);
    }

    [Fact]
    public async Task AReleaseOfASideHoldingNothingIsRefusedAndMovesNothing()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync("w@example.com", "refresh-w", Token);
        harness.Side.OutgoingEmail = null;
        harness.Side.OutgoingRefreshToken = null;
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result = await ReleaseAsync(coordinator);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SwitchRefusal.NothingToRelease);
        harness.Side.Calls.ShouldBe(["Dashboard"]);
    }

    [Fact]
    public async Task AReleaseIsRefusedWhenThatSideIsNotAnswering()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        harness.Side.DashboardError = "connection refused";
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result = await ReleaseAsync(coordinator);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SwitchRefusal.SideOffline);
        File.Exists(harness.JournalPath).ShouldBeFalse();
    }

    [Fact]
    public async Task AReleaseIsRefusedWhenThatSideCannotNameThePairUnderTheAccount()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        harness.Side.OutgoingRefreshToken = null;
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result = await ReleaseAsync(coordinator);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SwitchRefusal.LiveIdentityUnverified);
    }

    [Fact]
    public async Task AReleaseIsRefusedWhenTheSlotStillHoldsAPairForThatAccount()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        await CredentialFiles.WriteAsync(harness.FolderFor(Held), "refresh-stray", Token);
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result = await ReleaseAsync(coordinator);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SwitchRefusal.SideLiveAccountAmbiguous);
        (await FingerprintAtAsync(harness.PairPath(Held))).ShouldBe(CredentialFiles.Pair("refresh-stray").Fingerprint);
    }

    [Fact]
    public async Task AReleaseSetsADeadParkedPairAsideAndParksTheSidesNewLogin()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        await CredentialFiles.WriteAsync(harness.FolderFor(Held), "refresh-dead", Token);
        RefreshTokenFingerprint dead = CredentialFiles.Pair("refresh-dead").Fingerprint;
        harness.Quota.RecordLoginDead(WslSwitchHarness.Email(Held), dead);
        harness.Side.OutgoingRefreshToken = "refresh-relogin";
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result = await ReleaseAsync(coordinator);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.ToString() : string.Empty);
        result.Value.ParkedAs.ShouldBe(WslSwitchHarness.Email(Held));
        (await FingerprintAtAsync(harness.PairPath(Held))).ShouldBe(CredentialFiles.Pair("refresh-relogin").Fingerprint);
        (await FingerprintAtAsync(Path.Combine(
            harness.Options.SupersededQuarantineDirectory,
            Held + "-" + dead.Sha256Hex[..12] + WslSwitch.DeadLoginSuffix,
            FileSystemCredentialPairStore.FileName))).ShouldBe(dead);
    }

    [Fact]
    public async Task AReleaseIsRefusedWhileAHandOffForThatAccountIsAlreadyInTransit()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        await harness.WriteExportAsync(Held, "refresh-a", Token);
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result = await ReleaseAsync(coordinator);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SwitchRefusal.SlotInTransit);
        File.Exists(harness.ExportPath(Held)).ShouldBeTrue();
        File.Exists(harness.RecordPath(Held)).ShouldBeTrue();
    }

    [Fact]
    public async Task TheExportGateRefusesAReleaseWhoseBytesDoNotReadBackNativelyAndNothingIsCommitted()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        harness.Side.AnswerImport("refresh-corrupt", "refresh-a", Held);
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result = await ReleaseAsync(coordinator);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SwitchRefusal.ExportNotVerified);
        harness.Side.Calls.ShouldNotContain("Commit");
        File.Exists(harness.RecordPath(Held)).ShouldBeTrue();
        File.Exists(harness.PairPath(Held)).ShouldBeFalse();
        File.Exists(harness.JournalPath).ShouldBeFalse();
    }

    [Fact]
    public async Task ARefusedReleaseKeepsTheHolderRecordBecauseThatSideStillHoldsThePair()
    {
        using WslSwitchHarness harness = new();
        await SetUpAsync(harness);
        harness.Side.OnImport = _ => Task.FromResult(Result<ImportAnswer, string>.Success(
            new ImportAnswer(CredentialFiles.Pair("refresh-a").Fingerprint, WslSwitchHarness.Email(Held), false, null)));
        harness.Side.OnCommit = () => Task.FromResult(Result<ImportResult, string>.Failure("the side went away"));
        harness.Side.Status = new ImportStatus(false, null, null, null, "not imported: no record of it here");
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result = await ReleaseAsync(coordinator);

        result.IsFailure.ShouldBeTrue();
        HolderRecord? record = await HolderRecordFile.ReadAsync(harness.FolderFor(Held), Token);
        record!.Side.ShouldBe(SideName.Wsl);
        File.Exists(harness.PairPath(Held)).ShouldBeFalse();
        File.Exists(harness.JournalPath).ShouldBeFalse();
    }

    [Theory]
    [InlineData(WslSwitchStep.Claimed)]
    [InlineData(WslSwitchStep.ExportVerified)]
    [InlineData(WslSwitchStep.Imported)]
    [InlineData(WslSwitchStep.Parked)]
    public async Task ARestartAtEachStepOfAReleaseFinishesIt(WslSwitchStep reached)
    {
        using WslSwitchHarness harness = new();
        RefreshTokenFingerprint held = await SetUpAsync(harness);
        if (reached is not WslSwitchStep.Claimed)
        {
            await harness.WriteExportAsync(Held, "refresh-a", Token);
        }

        if (reached is WslSwitchStep.ExportVerified)
        {
            harness.Side.Status = new ImportStatus(false, ImportStep.Exported, null, null, "an import is in flight at Exported, before the swap");
        }

        if (reached is WslSwitchStep.Imported or WslSwitchStep.Parked)
        {
            harness.Side.Status = new ImportStatus(true, null, null, null, "the last release of " + Held + " completed");
        }

        if (reached is WslSwitchStep.Parked)
        {
            File.Move(harness.ExportPath(Held), harness.PairPath(Held));
            File.Delete(harness.RecordPath(Held));
        }

        await ReleaseJournalAtAsync(harness, reached, held);
        using WslSwitch coordinator = harness.Coordinator();

        WslReconciliation reconciled = await coordinator.ReconcileAsync(Token);

        reconciled.Banner.ShouldBeNull(reconciled.Outcome);
        (await FingerprintAtAsync(harness.PairPath(Held))).ShouldBe(held);
        File.Exists(harness.RecordPath(Held)).ShouldBeFalse();
        harness.MailboxFiles().ShouldBeEmpty();
        File.Exists(harness.JournalPath).ShouldBeFalse();
    }

    [Fact]
    public async Task AReleaseStandingAgainstAnOfflineSideBannersItsOwnDirectionAndClearsNothing()
    {
        using WslSwitchHarness harness = new();
        RefreshTokenFingerprint held = await SetUpAsync(harness);
        await ReleaseJournalAtAsync(harness, WslSwitchStep.Claimed, held);
        harness.Side.DashboardError = "connection refused";
        using WslSwitch coordinator = harness.Coordinator();

        WslReconciliation reconciled = await coordinator.ReconcileAsync(Token);

        reconciled.Banner.ShouldNotBeNull();
        reconciled.Banner.ShouldContain("in transit from wsl");
        reconciled.Banner.ShouldNotContain("stays claimed");
        File.Exists(harness.JournalPath).ShouldBeTrue();
        File.Exists(harness.RecordPath(Held)).ShouldBeTrue();
    }

    [Fact]
    public async Task AReleaseOfASupersededFamilyIsRefusedAndThenQuarantinedOnTheSecondClick()
    {
        using WslSwitchHarness harness = new();
        RefreshTokenFingerprint held = await SetUpAsync(harness);
        await CredentialFiles.WriteAsync(harness.FolderFor(Held), "refresh-fresh", Token);
        await SupersededFamilyFile.WriteAsync(
            harness.FolderFor(Held),
            new HolderRecord(SideName.Wsl, held, harness.Clock.GetUtcNow()),
            Token);
        using WslSwitch refusing = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> refused = await ReleaseAsync(refusing);

        refused.IsFailure.ShouldBeTrue();
        refused.Error.ShouldBe(SwitchRefusal.ForeignFamily);
        refusing.Dispose();

        using WslSwitch overriding_ = harness.Coordinator();
        Result<WslSwitchOutcome, SwitchRefusal> quarantined = await ReleaseAsync(overriding_, quarantineForeignFamily: true);

        quarantined.IsSuccess.ShouldBeTrue(quarantined.IsFailure ? quarantined.Error.ToString() : string.Empty);
        quarantined.Value.ParkedAs.ShouldBeNull();
        quarantined.Value.QuarantinedAt.ShouldNotBeNull();
        (await FingerprintAtAsync(quarantined.Value.QuarantinedAt)).ShouldBe(held);
        (await FingerprintAtAsync(harness.PairPath(Held))).ShouldBe(CredentialFiles.Pair("refresh-fresh").Fingerprint);
        harness.MailboxFiles().ShouldBeEmpty();
    }

    [Fact]
    public async Task AQuarantinedFamilyBlocksNoReleaseAndNothingHereDeletesIt()
    {
        using WslSwitchHarness harness = new();
        RefreshTokenFingerprint held = await SetUpAsync(harness);
        string quarantined = Path.Combine(
            harness.Options.SupersededQuarantineDirectory,
            Held + "-" + held.Sha256Hex[..12],
            FileSystemCredentialPairStore.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(quarantined)!);
        await File.WriteAllTextAsync(quarantined, CredentialFiles.Shape("refresh-old").ToJsonString(), Token);
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> result = await ReleaseAsync(coordinator);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.ToString() : string.Empty);
        (await FingerprintAtAsync(harness.PairPath(Held))).ShouldBe(held);
        (await FingerprintAtAsync(quarantined)).ShouldBe(CredentialFiles.Pair("refresh-old").Fingerprint);
    }

    [Fact]
    public async Task CancellingAReleaseClearsTheJournalAndLeavesTheAccountWithThatSide()
    {
        using WslSwitchHarness harness = new();
        RefreshTokenFingerprint held = await SetUpAsync(harness);
        await ReleaseJournalAtAsync(harness, WslSwitchStep.Claimed, held);
        harness.Side.Status = new ImportStatus(false, null, null, null, "not imported: no record of it here");
        using WslSwitch coordinator = harness.Coordinator();

        Result<string, string> cancelled = await coordinator.CancelAsync(Token);

        cancelled.IsSuccess.ShouldBeTrue(cancelled.IsFailure ? cancelled.Error : string.Empty);
        cancelled.Value.ShouldContain("that side still holds it");
        File.Exists(harness.JournalPath).ShouldBeFalse();
        File.Exists(harness.RecordPath(Held)).ShouldBeTrue();
        File.Exists(harness.PairPath(Held)).ShouldBeFalse();
    }

    [Fact]
    public async Task CancelIsUnavailableWhileThatSideHasNotAnsweredAboutARelease()
    {
        using WslSwitchHarness harness = new();
        RefreshTokenFingerprint held = await SetUpAsync(harness);
        await ReleaseJournalAtAsync(harness, WslSwitchStep.Claimed, held);
        harness.Side.StatusError = "connection refused";
        using WslSwitch coordinator = harness.Coordinator();

        Result<string, string> cancelled = await coordinator.CancelAsync(Token);

        cancelled.IsFailure.ShouldBeTrue();
        File.Exists(harness.JournalPath).ShouldBeTrue();
        File.Exists(harness.RecordPath(Held)).ShouldBeTrue();
    }

    private static Task ReleaseJournalAtAsync(WslSwitchHarness harness, WslSwitchStep step, RefreshTokenFingerprint held) =>
        harness.Journal.WriteAsync(
            new WslSwitchJournalEntry(
                SideName.Wsl,
                null,
                null,
                null,
                WslSwitchHarness.Email(Held),
                held,
                harness.FolderFor(Held),
                step,
                harness.Clock.GetUtcNow(),
                WslSwitchHarness.AccountJson(Held)),
            TestContext.Current.CancellationToken);
}
