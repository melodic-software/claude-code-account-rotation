using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Quota;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

public sealed class FollowerImportTests : IDisposable
{
    private const string OutgoingEmail = "a@example.com";
    private const string IncomingEmail = "b@example.com";
    private const string OutgoingToken = "refresh-a";
    private const string IncomingToken = "refresh-b";

    private readonly FollowerRoots _roots = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _roots.Dispose();

    private async Task<(RefreshTokenFingerprint Outgoing, RefreshTokenFingerprint Incoming)> SeedAsync()
    {
        RefreshTokenFingerprint outgoing = await _roots.WriteLiveAsync(OutgoingEmail, OutgoingToken, Token);
        RefreshTokenFingerprint incoming = await _roots.WriteClaimedAsync(IncomingEmail, IncomingToken, Token);
        return (outgoing, incoming);
    }

    [Fact]
    public async Task ImportAloneExportsTheOutgoingPairAndLeavesTheLivePairUntouched()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();

        Result<ImportAnswer, string> answer = await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        answer.IsSuccess.ShouldBeTrue(answer.IsFailure ? answer.Error : null);
        answer.Value.ExportedFingerprint.ShouldBe(fa);
        answer.Value.Outgoing.ShouldBe(new AccountEmail(OutgoingEmail));
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fa);
        (await FollowerRoots.FingerprintOfAsync(_roots.ExportPath(OutgoingEmail), Token)).ShouldBe(fa);
        (await FollowerRoots.FingerprintOfAsync(_roots.StagingPath, Token)).ShouldBe(fb);
        (await _roots.Journal().ReadOpenAsync(Token))!.StepReached.ShouldBe(ImportStep.Exported);
    }

    [Fact]
    public async Task ACommitAfterTheExportSwapsReleasesAndPatches()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        Result<ImportResult, string> result = await follower.CommitAsync(new AccountEmail(IncomingEmail), Token);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error : null);
        result.Value.Outgoing.ShouldBe(new AccountEmail(OutgoingEmail));
        result.Value.OutgoingFingerprint.ShouldBe(fa);
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fb);
        File.Exists(_roots.StagingPath).ShouldBeFalse();
        File.Exists(_roots.ClaimedPath(IncomingEmail)).ShouldBeFalse();
        (await FollowerRoots.FingerprintOfAsync(_roots.ExportPath(OutgoingEmail), Token)).ShouldBe(fa);
        (await _roots.Journal().ReadOpenAsync(Token)).ShouldBeNull();
        (await _roots.StateFile().ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(IncomingEmail);
    }

    [Fact]
    public async Task AStaleBlockASessionWritesBackAfterAnImportIsRepairedFromTheOwnerRecord()
    {
        (_, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);
        (await follower.CommitAsync(new AccountEmail(IncomingEmail), Token)).IsSuccess.ShouldBeTrue();
        await _roots.WriteStateFileAsync(OutgoingEmail, Token);

        IdentityRepair outcome = await follower.RepairStaleIdentityAsync(Token);

        outcome.ShouldBe(IdentityRepair.Repatched);
        (await _roots.StateFile().ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(IncomingEmail);
        (await follower.RepairStaleIdentityAsync(Token)).ShouldBe(IdentityRepair.NotNeeded);
    }

    [Fact]
    public async Task AnOwnerRecordWithoutABlockIsRepairedFromTheStoreSlotsProfile()
    {
        RefreshTokenFingerprint fb = await _roots.WriteLiveAsync(OutgoingEmail, IncomingToken, Token);
        Directory.CreateDirectory(Path.Combine(_roots.AppData, "state"));
        await File.WriteAllTextAsync(
            Path.Combine(_roots.AppData, "state", "live-owner.json"),
            new JsonObject { ["fingerprint"] = fb.Sha256Hex, ["email"] = IncomingEmail, ["at"] = _roots.Clock.GetUtcNow().ToString("O", System.Globalization.CultureInfo.InvariantCulture) }.ToJsonString(),
            Token);
        string slot = Path.Combine(_roots.Store, IncomingEmail);
        Directory.CreateDirectory(slot);
        await File.WriteAllTextAsync(Path.Combine(slot, "profile.json"), FollowerRoots.AccountJson(IncomingEmail).ToJsonString(), Token);
        using FollowerImport follower = _roots.Follower();

        (await follower.RepairStaleIdentityAsync(Token)).ShouldBe(IdentityRepair.Repatched);

        (await _roots.StateFile().ReadAccountBlockAsync(Token))!.Email!.Value.Value.ShouldBe(IncomingEmail);
    }

    [Fact]
    public async Task TheNextImportNamesThePairsOwnerAsOutgoingRatherThanAStaleBlock()
    {
        (_, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);
        (await follower.CommitAsync(new AccountEmail(IncomingEmail), Token)).IsSuccess.ShouldBeTrue();
        await _roots.WriteStateFileAsync(OutgoingEmail, Token);
        RefreshTokenFingerprint fc = await _roots.WriteClaimedAsync("c@example.com", "refresh-c", Token);

        Result<ImportAnswer, string> answer = await follower.ImportAsync(_roots.Request("c@example.com", fc, IncomingEmail), Token);

        answer.IsSuccess.ShouldBeTrue(answer.IsFailure ? answer.Error : null);
        answer.Value.Outgoing.ShouldBe(new AccountEmail(IncomingEmail));
        answer.Value.ExportedFingerprint.ShouldBe(fb);
    }

    [Fact]
    public async Task AFinishThatAppliesAnAccountRecordsOnboardingAndKeepsEveryOtherKey()
    {
        (_, RefreshTokenFingerprint fb) = await SeedAsync();
        string prefix = "{\n  \"numStartups\": 4,\n  \"userID\": \"kept-user\",\n  \"oauthAccount\": ";
        string accountValue = "{\"accountUuid\": \"uuid-a@example.com\", \"emailAddress\": \"a@example.com\"}";
        string afterAccount = ",\n  \"cachedChangelog\": \"kept\"\n";
        await File.WriteAllTextAsync(_roots.StateFilePath, prefix + accountValue + afterAccount + "}\n", Token);
        using FollowerImport follower = _roots.Follower();
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        Result<ImportResult, string> result = await follower.CommitAsync(new AccountEmail(IncomingEmail), Token);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error : null);
        string patched = await File.ReadAllTextAsync(_roots.StateFilePath, Token);
        string expectedTail = afterAccount + ",\n  \"hasCompletedOnboarding\": true\n}\n";
        patched.StartsWith(prefix, StringComparison.Ordinal).ShouldBeTrue();
        patched.EndsWith(expectedTail, StringComparison.Ordinal).ShouldBeTrue();
        JsonNode.Parse(patched[prefix.Length..^expectedTail.Length])!["emailAddress"]!.GetValue<string>().ShouldBe(IncomingEmail);
        JsonObject state = JsonNode.Parse(patched)!.AsObject();
        state.Count.ShouldBe(5);
        state["hasCompletedOnboarding"]!.GetValue<bool>().ShouldBeTrue();
        state["numStartups"]!.GetValue<int>().ShouldBe(4);
        state["userID"]!.GetValue<string>().ShouldBe("kept-user");
        state["cachedChangelog"]!.GetValue<string>().ShouldBe("kept");
        state.ContainsKey("lastOnboardingVersion").ShouldBeFalse();
    }

    [Fact]
    public async Task AFinishLeavesOnboardingAndItsVersionByteForByteWhenAlreadyDone()
    {
        (_, RefreshTokenFingerprint fb) = await SeedAsync();
        string prefix = "{\n  \"oauthAccount\": ";
        string accountValue = "{\"accountUuid\": \"uuid-a@example.com\", \"emailAddress\": \"a@example.com\"}";
        string suffix = ",\n  \"hasCompletedOnboarding\" : true,\n  \"lastOnboardingVersion\" : \"2.1.278-kept\",\n  \"userID\": \"kept\"\n}\n";
        await File.WriteAllTextAsync(_roots.StateFilePath, prefix + accountValue + suffix, Token);
        using FollowerImport follower = _roots.Follower();
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        Result<ImportResult, string> result = await follower.CommitAsync(new AccountEmail(IncomingEmail), Token);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error : null);
        string patched = await File.ReadAllTextAsync(_roots.StateFilePath, Token);
        patched.StartsWith(prefix, StringComparison.Ordinal).ShouldBeTrue();
        patched.EndsWith(suffix, StringComparison.Ordinal).ShouldBeTrue();
        JsonNode.Parse(patched[prefix.Length..^suffix.Length])!["emailAddress"]!.GetValue<string>().ShouldBe(IncomingEmail);
        JsonObject state = JsonNode.Parse(patched)!.AsObject();
        state["hasCompletedOnboarding"]!.GetValue<bool>().ShouldBeTrue();
        state["lastOnboardingVersion"]!.GetValue<string>().ShouldBe("2.1.278-kept");
        state["userID"]!.GetValue<string>().ShouldBe("kept");
    }

    [Fact]
    public async Task EveryFingerprintLandsInExactlyOneNonStagingFileAfterACompletedImport()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);
        await follower.CommitAsync(new AccountEmail(IncomingEmail), Token);

        (await _roots.NonStagingFilesHoldingAsync(fa, Token)).Count.ShouldBe(1);
        (await _roots.NonStagingFilesHoldingAsync(fb, Token)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task NoCodePathReachesTheSwapWithoutACommit()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();

        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);
        await follower.StatusAsync(Token);

        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fa);
    }

    [Fact]
    public async Task ACommitIsRefusedBeforeAnyImportAndAnsweredAlreadyImportedAfterOne()
    {
        (_, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();

        Result<ImportResult, string> beforeAnyImport = await follower.CommitAsync(new AccountEmail(IncomingEmail), Token);
        beforeAnyImport.IsFailure.ShouldBeTrue();
        beforeAnyImport.Error.ShouldContain("not imported");

        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);
        await follower.CommitAsync(new AccountEmail(IncomingEmail), Token);

        Result<ImportResult, string> afterTheImport = await follower.CommitAsync(new AccountEmail(IncomingEmail), Token);
        afterTheImport.IsSuccess.ShouldBeTrue();
        afterTheImport.Value.AlreadyImported.ShouldBeTrue();
    }

    [Theory]
    [InlineData(nameof(ImportStep.Planned))]
    [InlineData(nameof(ImportStep.Staged))]
    public async Task ACommitIsRefusedWhileTheJournalReadsAStepBeforeTheExport(string step)
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);
        ImportJournalEntry exported = (await _roots.Journal().ReadOpenAsync(Token))!;
        await _roots.Journal().WriteAsync(exported with { StepReached = Enum.Parse<ImportStep>(step) }, Token);

        Result<ImportResult, string> refused = await follower.CommitAsync(new AccountEmail(IncomingEmail), Token);

        refused.IsFailure.ShouldBeTrue();
        refused.Error.ShouldContain("the journal reads " + step);
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fa);
    }

    [Fact]
    public async Task AnAbortFromExportedDeletesTheExportAndTheStagingFileAndLeavesTheLivePair()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        Result<Unit, string> aborted = await follower.AbortAsync(new AccountEmail(IncomingEmail), Token);

        aborted.IsSuccess.ShouldBeTrue(aborted.IsFailure ? aborted.Error : null);
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fa);
        File.Exists(_roots.ExportPath(OutgoingEmail)).ShouldBeFalse();
        File.Exists(_roots.StagingPath).ShouldBeFalse();
        (await FollowerRoots.FingerprintOfAsync(_roots.ClaimedPath(IncomingEmail), Token)).ShouldBe(fb);
        (await _roots.Journal().ReadOpenAsync(Token)).ShouldBeNull();
        (await _roots.NonStagingFilesHoldingAsync(fa, Token)).Count.ShouldBe(1);
        (await _roots.NonStagingFilesHoldingAsync(fb, Token)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task AFailedNativeReadBackLeavesTheOutgoingPairRecoverable()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        await File.WriteAllTextAsync(_roots.ExportPath(OutgoingEmail), "{\"claudeAiOauth\":", Token);
        CredentialPair? nativeRead = await StagedImportCredentialPairStore.ReadFreshAsync(_roots.ExportPath(OutgoingEmail), Token);
        nativeRead.ShouldBeNull();

        await follower.AbortAsync(new AccountEmail(IncomingEmail), Token);

        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fa);
        (await _roots.NonStagingFilesHoldingAsync(fa, Token)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task AnAbsentConfirmationNeverSwapsAndLeavesTheOutgoingPairRecoverable()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower(idleTimeout: TimeSpan.FromSeconds(120), heartbeatInterval: TimeSpan.FromMilliseconds(30));
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        _roots.Clock.Advance(TimeSpan.FromSeconds(121));
        await WaitUntilAsync(() => !File.Exists(_roots.StagingPath));

        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fa);
        File.Exists(_roots.ExportPath(OutgoingEmail)).ShouldBeFalse();
        Result<ImportResult, string> late = await follower.CommitAsync(new AccountEmail(IncomingEmail), Token);
        late.IsFailure.ShouldBeTrue();
        late.Error.ShouldContain("not imported");
        (await _roots.NonStagingFilesHoldingAsync(fa, Token)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task ACommitLaterThanTheBudgetSelfAbortsWithTheLivePairUntouched()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower(commitBudget: TimeSpan.FromSeconds(20));
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        _roots.Clock.Advance(TimeSpan.FromSeconds(21));
        Result<ImportResult, string> late = await follower.CommitAsync(new AccountEmail(IncomingEmail), Token);

        late.IsFailure.ShouldBeTrue();
        late.Error.ShouldContain("not imported");
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fa);
        File.Exists(_roots.StagingPath).ShouldBeFalse();
        File.Exists(_roots.ExportPath(OutgoingEmail)).ShouldBeFalse();
    }

    [Fact]
    public async Task ALivePairRotatedBetweenTheExportAndTheCommitMakesTheSwapRefuse()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        await CredentialFiles.WriteAsync(_roots.LiveDirectory, "refresh-a-rotated", Token);
        var rotated = RefreshTokenFingerprint.FromRefreshToken("refresh-a-rotated");

        Result<ImportResult, string> commit = await follower.CommitAsync(new AccountEmail(IncomingEmail), Token);

        commit.IsFailure.ShouldBeTrue();
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(rotated);
        File.Exists(_roots.StagingPath).ShouldBeFalse();
        File.Exists(_roots.ExportPath(OutgoingEmail)).ShouldBeFalse();
        fa.ShouldNotBe(rotated);
    }

    [Fact]
    public async Task TheLockDirectoryMtimeIsRestampedWhileTheHoldLasts()
    {
        (_, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower(heartbeatInterval: TimeSpan.FromMilliseconds(30));
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        Directory.Exists(_roots.RefreshLockDirectory).ShouldBeTrue();
        Directory.SetLastWriteTimeUtc(_roots.RefreshLockDirectory, _roots.Clock.GetUtcNow().UtcDateTime);
        DateTime before = Directory.GetLastWriteTimeUtc(_roots.RefreshLockDirectory);
        _roots.Clock.Advance(TimeSpan.FromSeconds(19));
        await WaitUntilAsync(() => Directory.Exists(_roots.RefreshLockDirectory)
            && Directory.GetLastWriteTimeUtc(_roots.RefreshLockDirectory) > before);

        Directory.GetLastWriteTimeUtc(_roots.RefreshLockDirectory).ShouldBeGreaterThan(before);
        await follower.AbortAsync(new AccountEmail(IncomingEmail), Token);
    }

    [Fact]
    public async Task ASelfAbortThatCannotFinishLeavesTheFollowerServingRatherThanFaultingIt()
    {
        (_, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower(
            idleTimeout: TimeSpan.FromSeconds(1),
            heartbeatInterval: TimeSpan.FromMilliseconds(30));
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);
        File.Delete(_roots.ExportPath(OutgoingEmail));
        Directory.CreateDirectory(_roots.ExportPath(OutgoingEmail));

        _roots.Clock.Advance(TimeSpan.FromSeconds(30));
        await Task.Delay(200, Token);

        ImportStatus status = await follower.StatusAsync(Token, new AccountEmail(IncomingEmail));
        status.Imported.ShouldBeFalse();
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldNotBeNull();
        Directory.Delete(_roots.ExportPath(OutgoingEmail));
    }

    [Fact]
    public async Task TheRefreshLockIsHeldFromTheExportUntilTheCommitAndReleasedAfterIt()
    {
        (_, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();

        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);
        Directory.Exists(_roots.RefreshLockDirectory).ShouldBeTrue();

        await follower.CommitAsync(new AccountEmail(IncomingEmail), Token);
        Directory.Exists(_roots.RefreshLockDirectory).ShouldBeFalse();
    }

    [Fact]
    public async Task AFollowerWithNoLivePairAnswersExportedNoneAndImportsWithNothingExported()
    {
        RefreshTokenFingerprint fb = await _roots.WriteClaimedAsync(IncomingEmail, IncomingToken, Token);
        using FollowerImport follower = _roots.Follower();

        Result<ImportAnswer, string> answer = await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        answer.IsSuccess.ShouldBeTrue(answer.IsFailure ? answer.Error : null);
        answer.Value.ExportedFingerprint.ShouldBeNull();
        answer.Value.Outgoing.ShouldBeNull();
        Directory.EnumerateFiles(_roots.Mailbox, "*.incoming").ShouldBeEmpty();

        Result<ImportResult, string> result = await follower.CommitAsync(new AccountEmail(IncomingEmail), Token);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error : null);
        result.Value.Outgoing.ShouldBeNull();
        result.Value.OutgoingFingerprint.ShouldBeNull();
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fb);
        (await _roots.NonStagingFilesHoldingAsync(fb, Token)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task AClaimedFileRewrittenBetweenTheRequestAndTheStageFailsTheVerifyAndUnwinds()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        await File.WriteAllTextAsync(
            _roots.ClaimedPath(IncomingEmail),
            CredentialFiles.Shape("refresh-something-else").ToJsonString(),
            Token);
        using FollowerImport follower = _roots.Follower();

        Result<ImportAnswer, string> answer = await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        answer.IsFailure.ShouldBeTrue();
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fa);
        File.Exists(_roots.StagingPath).ShouldBeFalse();
        File.Exists(_roots.ExportPath(OutgoingEmail)).ShouldBeFalse();
        (await _roots.Journal().ReadOpenAsync(Token)).ShouldBeNull();
        Directory.Exists(_roots.RefreshLockDirectory).ShouldBeFalse();
    }

    [Fact]
    public async Task AnExportReadBackMismatchUnwindsAndLeavesTheLivePairUntouched()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();
        Directory.CreateDirectory(_roots.ExportPath(OutgoingEmail));

        Result<ImportAnswer, string> answer = await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        answer.IsFailure.ShouldBeTrue();
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fa);
        File.Exists(_roots.StagingPath).ShouldBeFalse();
        (await _roots.Journal().ReadOpenAsync(Token)).ShouldBeNull();
        (await _roots.NonStagingFilesHoldingAsync(fa, Token)).Count.ShouldBe(1);
        (await _roots.NonStagingFilesHoldingAsync(fb, Token)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task AReIssuedRequestAfterACompletedImportIsAnsweredAlreadyImported()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);
        await follower.CommitAsync(new AccountEmail(IncomingEmail), Token);

        Result<ImportAnswer, string> again = await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        again.IsSuccess.ShouldBeTrue(again.IsFailure ? again.Error : null);
        again.Value.AlreadyImported.ShouldBeTrue();
        again.Value.Result!.Outgoing.ShouldBe(new AccountEmail(OutgoingEmail));
        again.Value.Result.OutgoingFingerprint.ShouldBe(fa);
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fb);
        (await _roots.NonStagingFilesHoldingAsync(fa, Token)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task AReIssuedRequestWhileTheHoldIsOpenReturnsTheSameExportedAnswer()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        Result<ImportAnswer, string> again = await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        again.IsSuccess.ShouldBeTrue(again.IsFailure ? again.Error : null);
        again.Value.ExportedFingerprint.ShouldBe(fa);
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fa);
    }

    [Fact]
    public async Task AnImportForAnotherAccountWhileAHoldIsOpenIsRefused()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        RefreshTokenFingerprint fc = await _roots.WriteClaimedAsync("c@example.com", "refresh-c", Token);
        using FollowerImport follower = _roots.Follower();
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        Result<ImportAnswer, string> other = await follower.ImportAsync(_roots.Request("c@example.com", fc), Token);

        other.IsFailure.ShouldBeTrue();
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fa);
    }

    [Fact]
    public async Task ARequestNamingAPathOutsideTheMailboxIsRefusedBeforeAnythingIsCopied()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();
        string outside = Path.Combine(_roots.Root, "elsewhere.credentials.json");
        await File.WriteAllTextAsync(outside, CredentialFiles.Shape(IncomingToken).ToJsonString(), Token);

        Result<ImportAnswer, string> claimedOutside = await follower.ImportAsync(
            _roots.Request(IncomingEmail, fb) with { ClaimedPath = outside },
            Token);
        Result<ImportAnswer, string> exportOutside = await follower.ImportAsync(
            _roots.Request(IncomingEmail, fb) with { ExportPath = Path.Combine(_roots.Root, "stolen.json") },
            Token);

        claimedOutside.IsFailure.ShouldBeTrue();
        claimedOutside.Error.ShouldContain("mailbox");
        exportOutside.IsFailure.ShouldBeTrue();
        exportOutside.Error.ShouldContain("mailbox");
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fa);
        File.Exists(Path.Combine(_roots.Root, "stolen.json")).ShouldBeFalse();
        File.Exists(_roots.StagingPath).ShouldBeFalse();
        Directory.Exists(_roots.RefreshLockDirectory).ShouldBeFalse();
    }

    [Fact]
    public async Task ALivePairTheStateFileNamesNoAccountForIsRefusedRatherThanExported()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        await File.WriteAllTextAsync(_roots.StateFilePath, "{\"numStartups\":4}", Token);
        using FollowerImport follower = _roots.Follower();

        Result<ImportAnswer, string> answer = await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        answer.IsFailure.ShouldBeTrue();
        answer.Error.ShouldContain("names no account");
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fa);
        File.Exists(_roots.ExportPath(OutgoingEmail)).ShouldBeFalse();
        Directory.Exists(_roots.RefreshLockDirectory).ShouldBeFalse();
    }

    [Fact]
    public async Task AnUnwindAskedForAfterTheSwapFinishesTheImportInsteadOfDeletingTheExport()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        File.Move(_roots.StagingPath, _roots.LivePath, overwrite: true);
        (await _roots.Journal().ReadOpenAsync(Token))!.StepReached.ShouldBe(ImportStep.Exported);

        Result<Unit, string> aborted = await follower.AbortAsync(new AccountEmail(IncomingEmail), Token);

        aborted.IsFailure.ShouldBeTrue();
        aborted.Error.ShouldContain("not aborted");
        (await FollowerRoots.FingerprintOfAsync(_roots.ExportPath(OutgoingEmail), Token)).ShouldBe(fa);
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fb);
        File.Exists(_roots.ClaimedPath(IncomingEmail)).ShouldBeFalse();
        (await _roots.Journal().ReadOpenAsync(Token)).ShouldBeNull();
        (await _roots.NonStagingFilesHoldingAsync(fa, Token)).Count.ShouldBe(1);
        (await _roots.NonStagingFilesHoldingAsync(fb, Token)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task ACommitRetriedAfterAFirstOneDiedPastTheSwapAnswersImported()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);
        File.Move(_roots.StagingPath, _roots.LivePath, overwrite: true);

        Result<ImportResult, string> retried = await follower.CommitAsync(new AccountEmail(IncomingEmail), Token);

        retried.IsSuccess.ShouldBeTrue(retried.IsFailure ? retried.Error : null);
        retried.Value.Outgoing.ShouldBe(new AccountEmail(OutgoingEmail));
        retried.Value.OutgoingFingerprint.ShouldBe(fa);
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fb);
        (await FollowerRoots.FingerprintOfAsync(_roots.ExportPath(OutgoingEmail), Token)).ShouldBe(fa);
        (await _roots.NonStagingFilesHoldingAsync(fa, Token)).Count.ShouldBe(1);
        (await _roots.NonStagingFilesHoldingAsync(fb, Token)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task ACommitRetriedAfterAFirstOneThrewPartWayThroughTheBookkeepingFinishesIt()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        bool failOnce = true;
        ClaudeStateFile flaky = new(_roots.StateFilePath, _ =>
        {
            if (failOnce)
            {
                failOnce = false;
                throw new IOException("the state file is locked");
            }

            return Task.CompletedTask;
        });
        using FollowerImport follower = _roots.Follower(stateFile: flaky);
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        await Should.ThrowAsync<IOException>(() => follower.CommitAsync(new AccountEmail(IncomingEmail), Token));
        (await _roots.Journal().ReadOpenAsync(Token))!.StepReached.ShouldBe(ImportStep.Released);

        Result<ImportResult, string> retried = await follower.CommitAsync(new AccountEmail(IncomingEmail), Token);

        retried.IsSuccess.ShouldBeTrue(retried.IsFailure ? retried.Error : null);
        retried.Value.Outgoing.ShouldBe(new AccountEmail(OutgoingEmail));
        retried.Value.OutgoingFingerprint.ShouldBe(fa);
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fb);
        (await FollowerRoots.FingerprintOfAsync(_roots.ExportPath(OutgoingEmail), Token)).ShouldBe(fa);
        (await _roots.StateFile().ReadAccountBlockAsync(Token))!.Email.ShouldBe(new AccountEmail(IncomingEmail));
        (await _roots.Journal().ReadOpenAsync(Token)).ShouldBeNull();
        Directory.Exists(_roots.RefreshLockDirectory).ShouldBeFalse();
    }

    [Fact]
    public async Task AnAccountBlockThatDoesNotNameTheIncomingAccountIsRefusedBeforeStaging()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();
        ImportRequest request = _roots.Request(IncomingEmail, fb);

        foreach (System.Text.Json.Nodes.JsonObject block in new System.Text.Json.Nodes.JsonObject[]
        {
            [],
            FollowerRoots.AccountJson("c@example.com"),
            new() { ["emailAddress"] = 42 },
        })
        {
            Result<ImportAnswer, string> answer = await follower.ImportAsync(request with { Account = block }, Token);

            answer.IsFailure.ShouldBeTrue();
            answer.Error.ShouldContain("account block");
        }

        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fa);
        File.Exists(_roots.ClaimedPath(IncomingEmail)).ShouldBeTrue();
        File.Exists(_roots.StagingPath).ShouldBeFalse();
        (await _roots.Journal().ReadOpenAsync(Token)).ShouldBeNull();
        Directory.Exists(_roots.RefreshLockDirectory).ShouldBeFalse();
    }

    [Fact]
    public async Task AStatusReadTakenWhileACommitIsPatchingWaitsForItAndNeverPairsOneAccountWithTheOthersFingerprint()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        FollowerImport? follower = null;
        Task<ImportStatus>? during = null;
        ClaudeStateFile patching = new(_roots.StateFilePath, async _ =>
        {
            during ??= follower!.StatusAsync(Token);
            await Task.WhenAny(during, Task.Delay(200, Token));
        });
        using FollowerImport created = _roots.Follower(stateFile: patching);
        follower = created;
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        ImportStatus held = await follower.StatusAsync(Token);
        await follower.CommitAsync(new AccountEmail(IncomingEmail), Token);
        ImportStatus snapshot = await during!;

        held.LiveFingerprint.ShouldBe(fa);
        held.LiveAccount!.Email.ShouldBe(new AccountEmail(OutgoingEmail));
        snapshot.LiveFingerprint.ShouldBe(fb);
        snapshot.LiveAccount!.Email.ShouldBe(new AccountEmail(IncomingEmail));
    }

    [Fact]
    public async Task ARequestWhoseClaimedAndExportPathsAreTheSameFileIsRefused()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();
        string shared = _roots.ClaimedPath(IncomingEmail);

        Result<ImportAnswer, string> answer = await follower.ImportAsync(
            _roots.Request(IncomingEmail, fb) with { ExportPath = shared },
            Token);

        answer.IsFailure.ShouldBeTrue();
        answer.Error.ShouldContain("same file");
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fa);
        (await FollowerRoots.FingerprintOfAsync(shared, Token)).ShouldBe(fb);
        Directory.Exists(_roots.RefreshLockDirectory).ShouldBeFalse();
    }

    [Fact]
    public async Task AReconcilerUnwindLeavesNoStateThatReadsAsATornSwap()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using (FollowerImport follower = _roots.Follower())
        {
            await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);
        }

        await _roots.Reconciler().ReconcileAsync(Token);

        File.Exists(_roots.StagingPath).ShouldBeFalse();
        File.Exists(_roots.ExportPath(OutgoingEmail)).ShouldBeFalse();
        (await _roots.Journal().ReadOpenAsync(Token)).ShouldBeNull();
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fa);
        (await FollowerRoots.FingerprintOfAsync(_roots.ClaimedPath(IncomingEmail), Token)).ShouldBe(fb);
    }

    [Fact]
    public async Task ACleanupInterruptedAfterItsStagingDeleteIsStillReadAsNotSwapped()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using (FollowerImport follower = _roots.Follower())
        {
            await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);
            File.Delete(_roots.StagingPath);
        }

        ImportReconciliation done = await _roots.Reconciler().ReconcileAsync(Token);

        done.Imported.ShouldBeFalse();
        (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(fa);
        (await FollowerRoots.FingerprintOfAsync(_roots.ClaimedPath(IncomingEmail), Token)).ShouldBe(fb);
        File.Exists(_roots.ExportPath(OutgoingEmail)).ShouldBeFalse();
        (await _roots.NonStagingFilesHoldingAsync(fa, Token)).Count.ShouldBe(1);
        (await _roots.NonStagingFilesHoldingAsync(fb, Token)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task AStatusReadForOneAccountIgnoresAnImportInFlightForAnother()
    {
        (_, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);
        File.Move(_roots.StagingPath, _roots.LivePath, overwrite: true);

        ImportStatus other = await follower.StatusAsync(Token, new AccountEmail("c@example.com"));

        other.Imported.ShouldBeFalse();
        other.Detail.ShouldContain(IncomingEmail);
    }

    [Fact]
    public async Task AStatusReadWhileTheSwapIsFinishingReportsImported()
    {
        (_, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();
        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);
        File.Move(_roots.StagingPath, _roots.LivePath, overwrite: true);

        ImportStatus status = await follower.StatusAsync(Token);

        status.JournalStep.ShouldBe(ImportStep.Exported);
        status.Imported.ShouldBeTrue();
    }

    [Fact]
    public async Task AnImportCancelledPartWayThroughGivesTheGateAndTheLockBack()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(
            () => follower.ImportAsync(_roots.Request(IncomingEmail, fb), cancelled.Token));

        Directory.Exists(_roots.RefreshLockDirectory).ShouldBeFalse();
        Result<ImportAnswer, string> next = await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);
        next.IsSuccess.ShouldBeTrue(next.IsFailure ? next.Error : null);
        next.Value.ExportedFingerprint.ShouldBe(fa);
    }

    [Fact]
    public async Task AnImportCancelledWhileWaitingForTheRefreshLockGivesTheGateBack()
    {
        (RefreshTokenFingerprint fa, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();
        await follower.StatusAsync(Token);
        Directory.CreateDirectory(_roots.RefreshLockDirectory);
        Directory.SetLastWriteTimeUtc(_roots.RefreshLockDirectory, _roots.Clock.GetUtcNow().UtcDateTime);
        using var hangUp = CancellationTokenSource.CreateLinkedTokenSource(Token);
        hangUp.CancelAfter(TimeSpan.FromMilliseconds(200));

        await Should.ThrowAsync<OperationCanceledException>(
            () => follower.ImportAsync(_roots.Request(IncomingEmail, fb), hangUp.Token));

        Directory.Delete(_roots.RefreshLockDirectory);
        Result<ImportAnswer, string> next = await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);
        next.IsSuccess.ShouldBeTrue(next.IsFailure ? next.Error : null);
        next.Value.ExportedFingerprint.ShouldBe(fa);
    }

    public static bool OnUnix => !OperatingSystem.IsWindows();

    [UnsupportedOSPlatform("windows")]
    [Fact(SkipUnless = nameof(OnUnix), Skip = "File modes are a Unix behavior")]
    public async Task TheStagedAndSwappedPairsAreOwnerOnlyOnUnix()
    {
        (_, RefreshTokenFingerprint fb) = await SeedAsync();
        using FollowerImport follower = _roots.Follower();

        await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);

        File.GetUnixFileMode(_roots.StagingPath).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);

        await follower.CommitAsync(new AccountEmail(IncomingEmail), Token);

        File.GetUnixFileMode(_roots.LivePath).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public async Task AnImportRefusesWhileAnExpiredTokenCliUsageReadIsRenewingAndSucceedsOnceFinished()
    {
        await File.WriteAllTextAsync(
            _roots.LivePath,
            CredentialFiles.Shape(OutgoingToken, accessTokenExpiresAt: _roots.Clock.GetUtcNow().AddHours(-1)).ToJsonString(),
            Token);
        await _roots.WriteStateFileAsync(OutgoingEmail, Token);
        var originalFp = RefreshTokenFingerprint.FromRefreshToken(OutgoingToken);
        RefreshTokenFingerprint fb = await _roots.WriteClaimedAsync(IncomingEmail, IncomingToken, Token);
        using FollowerImport follower = _roots.Follower();

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingCli = new BlockingLiveUsageReader(started, release, async ct =>
        {
            _ = await _roots.WriteLiveAsync(OutgoingEmail, "refresh-a-renewed", ct);
            return Result<LiveUsageAnswer, string>.Success(
                new LiveUsageAnswer(
                    new JsonObject { ["limits"] = new JsonArray(new JsonObject { ["id"] = "seven_day", ["percent"] = 25 }) },
                    _roots.Clock.GetUtcNow()));
        });
        var usage = new ScriptedUsage();

        Task<PeerUsageRead> usageTask = follower.ReadUsageAsync(new AccountEmail(OutgoingEmail), originalFp, usage, blockingCli, Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);

        Result<ImportAnswer, string> duringRenewal = await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);
        duringRenewal.IsFailure.ShouldBeTrue();
        duringRenewal.Error.ShouldContain("actively renewing");
        File.Exists(_roots.ExportPath(OutgoingEmail)).ShouldBeFalse("must not export superseded refresh token while CLI renews");

        release.TrySetResult();
        PeerUsageRead usageResult = await usageTask;
        usageResult.Outcome.ShouldBe(PeerUsageOutcome.Read);
        usage.Calls.ShouldBe(0);

        var renewedFp = RefreshTokenFingerprint.FromRefreshToken("refresh-a-renewed");
        Result<ImportAnswer, string> afterRenewal = await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);
        afterRenewal.IsSuccess.ShouldBeTrue(afterRenewal.IsFailure ? afterRenewal.Error : null);
        afterRenewal.Value.ExportedFingerprint.ShouldBe(renewedFp);

        Result<ImportResult, string> committed = await follower.CommitAsync(new AccountEmail(IncomingEmail), Token);
        committed.IsSuccess.ShouldBeTrue(committed.IsFailure ? committed.Error : null);
        committed.Value.OutgoingFingerprint.ShouldBe(renewedFp);
    }

    [Fact]
    public async Task AnExpiredTokenCliUsageReadFailureStillClearsTheRenewalGuard()
    {
        await File.WriteAllTextAsync(
            _roots.LivePath,
            CredentialFiles.Shape(OutgoingToken, accessTokenExpiresAt: _roots.Clock.GetUtcNow().AddHours(-1)).ToJsonString(),
            Token);
        await _roots.WriteStateFileAsync(OutgoingEmail, Token);
        var originalFp = RefreshTokenFingerprint.FromRefreshToken(OutgoingToken);
        RefreshTokenFingerprint fb = await _roots.WriteClaimedAsync(IncomingEmail, IncomingToken, Token);
        using FollowerImport follower = _roots.Follower();

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failingCli = new BlockingLiveUsageReader(started, release, static _ =>
            Task.FromResult(Result<LiveUsageAnswer, string>.Failure("cli exited non-zero")));
        var usage = new ScriptedUsage();

        Task<PeerUsageRead> usageTask = follower.ReadUsageAsync(new AccountEmail(OutgoingEmail), originalFp, usage, failingCli, Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);

        (await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token)).IsFailure.ShouldBeTrue();

        release.TrySetResult();
        PeerUsageRead usageResult = await usageTask;
        usageResult.Outcome.ShouldBe(PeerUsageOutcome.SessionWillRefresh);

        Result<ImportAnswer, string> afterFailure = await follower.ImportAsync(_roots.Request(IncomingEmail, fb), Token);
        afterFailure.IsSuccess.ShouldBeTrue(afterFailure.IsFailure ? afterFailure.Error : null);
    }

    private sealed class BlockingLiveUsageReader(
        TaskCompletionSource started,
        TaskCompletionSource release,
        Func<CancellationToken, Task<Result<LiveUsageAnswer, string>>> onComplete) : ILiveUsageReader
    {
        public async Task<Result<LiveUsageAnswer, string>> ReadAsync(CancellationToken cancellationToken)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return await onComplete(cancellationToken);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTimeOffset deadline = TimeProvider.System.GetUtcNow().AddSeconds(5);
        while (!condition() && TimeProvider.System.GetUtcNow() < deadline)
        {
            await Task.Delay(10, Token);
        }
    }
}
