using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Tests.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Tests.Quota;

public sealed class MultiSessionQuotaRefreshTests
{
    private const string Alice = "alice@example.com";
    private const string Bob = "bob@example.com";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task LiveAsBobAsync(RefreshHarness harness)
    {
        await harness.WriteLiveIdentityAsync(Bob, Token);
        await harness.WriteLivePairAsync("refresh-bob-live", harness.Valid, Token);
    }

    private static async Task<string> HoldDefaultByWslAsync(RefreshHarness harness)
    {
        string folder = await harness.ParkAsync(Alice, "refresh-alice-default", harness.Valid, Token);
        File.Delete(Path.Combine(folder, CredentialFiles.FileName));
        await HolderRecordFile.WriteAsync(
            folder,
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-alice-default").Fingerprint, harness.Clock.GetUtcNow()),
            Token);
        return folder;
    }

    private static async Task<string> ParkFamilyAsync(RefreshHarness harness, string family, string refreshToken, DateTimeOffset accessTokenExpiresAt)
    {
        string folder = SessionFamilyStore.SlotPathFor(harness.FolderFor(Alice), SessionFamilyId.Parse(family).Value);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(
            Path.Combine(folder, CredentialFiles.FileName),
            CredentialFiles.Shape(refreshToken, accessTokenExpiresAt, harness.Clock.GetUtcNow().AddDays(28)).ToJsonString(),
            Token);
        return folder;
    }

    [Fact]
    public async Task RefreshPassReadsParkedSecondarySessionFamilyWhenPrimaryIsHeldElsewhere()
    {
        using RefreshHarness harness = new(sharedStore: true);
        await LiveAsBobAsync(harness);
        await HoldDefaultByWslAsync(harness);

        await ParkFamilyAsync(harness, "s2", "refresh-alice-s2", harness.Valid);

        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok());

        await harness.Engine.RunAsync(RefreshRequest.One(RefreshHarness.Email(Alice)), Token);

        harness.Usage.Calls.ShouldBe(1);
        harness.OutcomeFor(Alice).ShouldNotBeNull();
        harness.OutcomeFor(Alice)!.Kind.ShouldBe(RefreshOutcomeKind.Read);
    }

    [Fact]
    public async Task RetryPausedLoginRetriesPausedSecondarySessionFamilyWhenPrimaryIsHeldElsewhere()
    {
        using RefreshHarness harness = new(sharedStore: true);
        await LiveAsBobAsync(harness);
        await HoldDefaultByWslAsync(harness);

        string s2Folder = await ParkFamilyAsync(harness, "s2", "refresh-alice-s2-old", harness.Expired);

        AccountEmail aliceEmail = RefreshHarness.Email(Alice);
        RefreshTokenFingerprint s2Fp = CredentialFiles.Pair("refresh-alice-s2-old").Fingerprint;
        harness.State.RecordLoginDead(aliceEmail, s2Fp, harness.Clock.GetUtcNow().AddHours(6));
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Rotated("alice-s2-rotated", harness.Valid, harness.Clock.GetUtcNow().AddDays(28)));

        Result<Unit, SwitchRefusal> retry = await harness.Engine.RetryPausedLoginAsync(aliceEmail, Token);

        retry.IsSuccess.ShouldBeTrue();
        harness.Tokens.Calls.ShouldBe(1);
        harness.State.IsLoginDead(aliceEmail, s2Fp, harness.Clock.GetUtcNow()).ShouldBeFalse();
        (await CredentialFiles.FingerprintAsync(s2Folder, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-alice-s2-rotated").Fingerprint);
    }

    [Fact]
    public async Task RefreshPassResolvesWindowsHoldOnSecondarySessionFamilyWithoutTreatingItAsStale()
    {
        using RefreshHarness harness = new(sharedStore: true);
        string aliceFolder = await HoldDefaultByWslAsync(harness);

        SessionFamilyId s2 = SessionFamilyId.Parse("s2").Value;
        string s2Folder = SessionFamilyStore.SlotPathFor(aliceFolder, s2);
        Directory.CreateDirectory(s2Folder);
        await HolderRecordFile.WriteAsync(
            s2Folder,
            new HolderRecord(SideName.Windows, CredentialFiles.Pair("refresh-alice-s2-live").Fingerprint, harness.Clock.GetUtcNow(), SessionFamily: s2),
            Token);

        await harness.WriteLiveIdentityAsync(Alice, Token);
        await harness.WriteLivePairAsync("refresh-alice-s2-live", harness.Valid, Token);
        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok());

        await harness.Engine.RunAsync(RefreshRequest.One(RefreshHarness.Email(Alice)), Token);

        harness.Usage.Calls.ShouldBe(1);
        harness.OutcomeFor(Alice).ShouldNotBeNull();
        harness.OutcomeFor(Alice)!.Kind.ShouldBe(RefreshOutcomeKind.Read);
    }

    [Fact]
    public async Task RefreshPassSkipsTemporarilyDeadDefaultFamilyAndUsesHealthySecondary()
    {
        using RefreshHarness harness = new(sharedStore: true);
        await LiveAsBobAsync(harness);
        await harness.ParkAsync(Alice, "refresh-alice-default-temp-dead", harness.Valid, Token);
        AccountEmail aliceEmail = RefreshHarness.Email(Alice);
        RefreshTokenFingerprint defaultFp = CredentialFiles.Pair("refresh-alice-default-temp-dead").Fingerprint;
        harness.State.RecordLoginDead(aliceEmail, defaultFp, harness.Clock.GetUtcNow().AddHours(6));

        await ParkFamilyAsync(harness, "s2", "refresh-alice-s2-healthy", harness.Valid);

        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok());
        await harness.Engine.RunAsync(RefreshRequest.One(aliceEmail), Token);

        harness.Usage.Calls.ShouldBe(1);
        harness.OutcomeFor(Alice).ShouldNotBeNull();
        harness.OutcomeFor(Alice)!.Kind.ShouldBe(RefreshOutcomeKind.Read);
    }

    [Fact]
    public async Task RefreshPassSkipsMalformedDefaultFamilyAndUsesHealthySecondary()
    {
        using RefreshHarness harness = new(sharedStore: true);
        await LiveAsBobAsync(harness);
        await harness.ParkAsync(Alice, "refresh-alice-default-placeholder", harness.Valid, Token);
        await File.WriteAllTextAsync(Path.Combine(harness.FolderFor(Alice), CredentialFiles.FileName), "{malformed", Token);

        await ParkFamilyAsync(harness, "s2", "refresh-alice-s2-healthy", harness.Valid);

        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok());
        await harness.Engine.RunAsync(RefreshRequest.One(RefreshHarness.Email(Alice)), Token);

        harness.Usage.Calls.ShouldBe(1);
        harness.OutcomeFor(Alice).ShouldNotBeNull();
        harness.OutcomeFor(Alice)!.Kind.ShouldBe(RefreshOutcomeKind.Read);
    }

    [Fact]
    public async Task RefreshPassRetainsDeadMarksAcrossMultipleRejectedFamiliesAndReachesHealthyThirdFamily()
    {
        using RefreshHarness harness = new(sharedStore: true);
        await LiveAsBobAsync(harness);
        await harness.ParkAsync(Alice, "refresh-alice-default-dead", harness.Expired, Token);

        await ParkFamilyAsync(harness, "s2", "refresh-alice-s2-dead", harness.Expired);

        await ParkFamilyAsync(harness, "s3", "refresh-alice-s3-healthy", harness.Clock.GetUtcNow().AddHours(6));

        AccountEmail aliceEmail = RefreshHarness.Email(Alice);
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Failed(UsageReadFailureKind.LoginRejected));
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Failed(UsageReadFailureKind.LoginRejected));
        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok());

        await harness.Engine.RunAsync(RefreshRequest.One(aliceEmail), Token);
        harness.OutcomeFor(Alice)!.Kind.ShouldBe(RefreshOutcomeKind.LoginDead);

        harness.Clock.Advance(TimeSpan.FromHours(1));
        await harness.Engine.RunAsync(RefreshRequest.One(aliceEmail), Token);
        harness.OutcomeFor(Alice)!.Kind.ShouldBe(RefreshOutcomeKind.LoginDead);

        harness.Clock.Advance(TimeSpan.FromHours(1));
        await harness.Engine.RunAsync(RefreshRequest.One(aliceEmail), Token);
        harness.OutcomeFor(Alice)!.Kind.ShouldBe(RefreshOutcomeKind.Read);
        harness.Tokens.Calls.ShouldBe(2);
        harness.Usage.Calls.ShouldBe(1);
        harness.State.IsLoginRejected(aliceEmail, CredentialFiles.Pair("refresh-alice-default-dead").Fingerprint).ShouldBeTrue();
        harness.State.IsLoginRejected(aliceEmail, CredentialFiles.Pair("refresh-alice-s2-dead").Fingerprint).ShouldBeTrue();
    }

    [Fact]
    public async Task RefreshPassDelegatesToHeldRemoteFamilyWhenOnlyParkedFamilyIsRejected()
    {
        FakePeerRotationInstance side = new(mailbox: Path.GetTempPath()) { OutgoingEmail = null, OutgoingRefreshToken = null };
        JsonObject usageBody = new()
        {
            ["limits"] = new JsonArray(new JsonObject { ["kind"] = "session", ["percent"] = 37, ["is_active"] = true }),
        };
        side.UsageAnswers.Enqueue(Result<PeerUsageRead, string>.Success(
            new PeerUsageRead(PeerUsageOutcome.Read, usageBody, RetryAfter: null, Detail: "Read")));

        using RefreshHarness harness = new(sharedStore: true, side);
        await LiveAsBobAsync(harness);
        await harness.ParkAsync(Alice, "refresh-alice-default-rejected", harness.Valid, Token);

        AccountEmail aliceEmail = RefreshHarness.Email(Alice);
        harness.State.RecordLoginDead(aliceEmail, CredentialFiles.Pair("refresh-alice-default-rejected").Fingerprint);

        SessionFamilyId s2 = SessionFamilyId.Parse("s2").Value;
        string s2Folder = SessionFamilyStore.SlotPathFor(harness.FolderFor(Alice), s2);
        Directory.CreateDirectory(s2Folder);
        await HolderRecordFile.WriteAsync(
            s2Folder,
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-alice-s2-wsl").Fingerprint, harness.Clock.GetUtcNow(), SessionFamily: s2),
            Token);

        await harness.Engine.RunAsync(RefreshRequest.One(aliceEmail), Token);

        harness.OutcomeFor(Alice).ShouldNotBeNull();
        harness.OutcomeFor(Alice)!.Kind.ShouldBe(RefreshOutcomeKind.Read);
        harness.Usage.Calls.ShouldBe(0);
    }

    [Fact]
    public void LoginMarksKeepTheLatestSixteenSessionsOfAnAccount()
    {
        QuotaState state = new();
        AccountEmail account = AccountEmail.Parse(Alice).Value;
        DateTimeOffset now = new(2026, 9, 20, 9, 0, 0, TimeSpan.Zero);
        RefreshTokenFingerprint[] sessions = [.. Enumerable.Range(0, 17).Select(static index => CredentialFiles.Pair("refresh-" + index).Fingerprint)];
        foreach (RefreshTokenFingerprint session in sessions)
        {
            state.RecordLoginDead(account, session);
            state.RecordRefreshBadRequest(account, session).ShouldBe(1);
        }

        state.ClearLoginDead(account, sessions[1]);
        state.ClearRefreshBadRequests(account, sessions[1]);

        sessions.Select(session => state.IsLoginDead(account, session, now)).ShouldBe([false, false, .. Enumerable.Repeat(true, 15)]);
        sessions[1..].Select(session => state.RecordRefreshBadRequest(account, session)).ShouldBe([1, .. Enumerable.Repeat(2, 15)]);
    }
}
