using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

public sealed class MultiSessionSwitchTests
{
    private const string Alice = "alice@example.com";
    private const string Bob = "bob@example.com";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WslTakesSecondaryParkedFamilyWhileWindowsStaysLiveOnDefaultAndParksBackToSecondarySlot()
    {
        using WslSwitchHarness harness = new();
        harness.Side.OutgoingEmail = null;
        harness.Side.OutgoingRefreshToken = null;
        await harness.WriteLeaderLiveAsync(Alice, "refresh-alice-win", Token);
        await harness.IdentifiedSlotAsync(Alice, Token);
        await HolderRecordFile.WriteAsync(
            harness.FolderFor(Alice),
            new HolderRecord(SideName.Windows, CredentialFiles.Pair("refresh-alice-win").Fingerprint, harness.Clock.GetUtcNow()),
            Token);

        SessionFamilyId s2 = SessionFamilyId.Parse("s2").Value;
        string s2Folder = SessionFamilyStore.SlotPathFor(harness.FolderFor(Alice), s2);
        Directory.CreateDirectory(s2Folder);
        await CredentialFiles.WriteAsync(s2Folder, "refresh-alice-s2", Token);

        _ = await harness.ParkedSlotAsync(Bob, "refresh-bob", Token);
        using WslSwitch coordinator = harness.Coordinator();

        Result<WslSwitchOutcome, SwitchRefusal> toAlice =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Alice), quarantineForeignFamily: false, Token);

        toAlice.IsSuccess.ShouldBeTrue(toAlice.IsFailure ? toAlice.Error.ToString() : string.Empty);
        toAlice.Value.Now.ShouldBe(WslSwitchHarness.Email(Alice));
        File.Exists(Path.Combine(s2Folder, CredentialFiles.FileName)).ShouldBeFalse();
        HolderRecord? s2Holder = await HolderRecordFile.ReadAsync(s2Folder, Token);
        s2Holder.ShouldNotBeNull();
        s2Holder.Side.ShouldBe(SideName.Wsl);
        s2Holder.SessionFamily.ShouldBe(s2);
        (await HolderRecordFile.ReadAsync(harness.FolderFor(Alice), Token))!.Side.ShouldBe(SideName.Windows);
        (await CredentialFiles.FingerprintAsync(harness.LiveDirectory, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-alice-win").Fingerprint);

        harness.Side.OutgoingEmail = Alice;
        harness.Side.OutgoingRefreshToken = "refresh-alice-s2";

        Result<WslSwitchOutcome, SwitchRefusal> toBob =
            await coordinator.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Bob), quarantineForeignFamily: false, Token);

        toBob.IsSuccess.ShouldBeTrue(toBob.IsFailure ? toBob.Error.ToString() : string.Empty);
        toBob.Value.Now.ShouldBe(WslSwitchHarness.Email(Bob));
        toBob.Value.ParkedAs.ShouldBe(WslSwitchHarness.Email(Alice));
        File.Exists(Path.Combine(s2Folder, CredentialFiles.FileName)).ShouldBeTrue();
        File.Exists(HolderRecordFile.PathIn(s2Folder)).ShouldBeFalse();
        (await CredentialFiles.FingerprintAsync(s2Folder, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-alice-s2").Fingerprint);
        (await HolderRecordFile.ReadAsync(harness.FolderFor(Alice), Token))!.Side.ShouldBe(SideName.Windows);
    }

    [Fact]
    public async Task WindowsTakesSecondaryParkedFamilyWhileWslHoldsDefaultAndParksBackToSecondaryEvenAfterRotation()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync(Bob, "refresh-bob", Token);
        await harness.IdentifiedSlotAsync(Alice, Token);
        await HolderRecordFile.WriteAsync(
            harness.FolderFor(Alice),
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-alice-wsl").Fingerprint, harness.Clock.GetUtcNow()),
            Token);

        SessionFamilyId s2 = SessionFamilyId.Parse("s2").Value;
        string s2Folder = SessionFamilyStore.SlotPathFor(harness.FolderFor(Alice), s2);
        Directory.CreateDirectory(s2Folder);
        await CredentialFiles.WriteAsync(s2Folder, "refresh-alice-s2", Token);

        LiveDirectorySwitch windowsSwitch = BuildWindowsSwitch(harness);

        Result<SwitchOutcome, SwitchRefusal> toAlice = await windowsSwitch.SwitchToAsync(WslSwitchHarness.Email(Alice), Token);
        toAlice.IsSuccess.ShouldBeTrue(toAlice.IsFailure ? toAlice.Error.ToString() : string.Empty);
        toAlice.Value.Now.ShouldBe(WslSwitchHarness.Email(Alice));
        File.Exists(Path.Combine(s2Folder, CredentialFiles.FileName)).ShouldBeFalse();
        (await HolderRecordFile.ReadAsync(s2Folder, Token))!.Side.ShouldBe(SideName.Windows);
        (await HolderRecordFile.ReadAsync(harness.FolderFor(Alice), Token))!.Side.ShouldBe(SideName.Wsl);

        await CredentialFiles.WriteAsync(harness.LiveDirectory, "refresh-alice-s2-rotated", Token);

        Result<SwitchOutcome, SwitchRefusal> backToBob = await windowsSwitch.SwitchToAsync(WslSwitchHarness.Email(Bob), Token);
        backToBob.IsSuccess.ShouldBeTrue(backToBob.IsFailure ? backToBob.Error.ToString() : string.Empty);
        backToBob.Value.Now.ShouldBe(WslSwitchHarness.Email(Bob));
        backToBob.Value.ParkedAs.ShouldBe(WslSwitchHarness.Email(Alice));

        File.Exists(Path.Combine(s2Folder, CredentialFiles.FileName)).ShouldBeTrue();
        (await CredentialFiles.FingerprintAsync(s2Folder, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-alice-s2-rotated").Fingerprint);
        File.Exists(HolderRecordFile.PathIn(s2Folder)).ShouldBeFalse();
        File.Exists(Path.Combine(harness.FolderFor(Alice), CredentialFiles.FileName)).ShouldBeFalse();
        (await HolderRecordFile.ReadAsync(harness.FolderFor(Alice), Token))!.Side.ShouldBe(SideName.Wsl);
    }

    [Fact]
    public async Task ReconciliationQuarantinesDuplicateFingerprintAcrossSecondarySessionFamily()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync(Alice, "refresh-shared-dup", Token);
        await harness.IdentifiedSlotAsync(Alice, Token);
        string s2Folder = SessionFamilyStore.SlotPathFor(harness.FolderFor(Alice), SessionFamilyId.Parse("s2").Value);
        Directory.CreateDirectory(s2Folder);
        await CredentialFiles.WriteAsync(s2Folder, "refresh-shared-dup", Token);

        LiveDirectorySwitch windowsSwitch = BuildWindowsSwitch(harness);
        ReconciliationReport report = await windowsSwitch.ReconcileAsync(Token);

        report.Quarantined.Count.ShouldBe(1);
        report.SwitchingBlocked.ShouldBeTrue();
        File.Exists(Path.Combine(s2Folder, CredentialFiles.FileName)).ShouldBeFalse();
        File.Exists(Path.Combine(harness.LiveDirectory, CredentialFiles.FileName)).ShouldBeTrue();
    }

    [Fact]
    public async Task SwitchToWindowsFallsBackToHealthySecondaryFamilyWhenDefaultCredentialsAreMalformed()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync(Bob, "refresh-bob-live", Token);
        await harness.IdentifiedSlotAsync(Bob, Token);
        await harness.IdentifiedSlotAsync(Alice, Token);
        await File.WriteAllTextAsync(Path.Combine(harness.FolderFor(Alice), CredentialFiles.FileName), "{malformed", Token);

        string s2Folder = SessionFamilyStore.SlotPathFor(harness.FolderFor(Alice), SessionFamilyId.Parse("s2").Value);
        Directory.CreateDirectory(s2Folder);
        await CredentialFiles.WriteAsync(s2Folder, "refresh-alice-s2-healthy", Token);

        LiveDirectorySwitch windowsSwitch = BuildWindowsSwitch(harness);
        Result<SwitchOutcome, SwitchRefusal> switched = await windowsSwitch.SwitchToAsync(WslSwitchHarness.Email(Alice), Token);

        switched.IsSuccess.ShouldBeTrue(switched.IsFailure ? switched.Error.ToString() : string.Empty);
        switched.Value.Now.ShouldBe(WslSwitchHarness.Email(Alice));
        (await CredentialFiles.FingerprintAsync(harness.LiveDirectory, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-alice-s2-healthy").Fingerprint);
        (await HolderRecordFile.ReadAsync(s2Folder, Token))!.SessionFamily.ShouldBe(SessionFamilyId.Parse("s2").Value);
    }

    [Fact]
    public async Task WslSwitchResolvesSupersededRecordOnSecondarySlotWithoutOverwritingWindowsDefaultHolder()
    {
        using WslSwitchHarness harness = new();
        await harness.WriteLeaderLiveAsync(Alice, "refresh-alice-win", Token);
        await harness.IdentifiedSlotAsync(Alice, Token);
        await HolderRecordFile.WriteAsync(
            harness.FolderFor(Alice),
            new HolderRecord(SideName.Windows, CredentialFiles.Pair("refresh-alice-win").Fingerprint, harness.Clock.GetUtcNow()),
            Token);

        string s2Folder = SessionFamilyStore.SlotPathFor(harness.FolderFor(Alice), SessionFamilyId.Parse("s2").Value);
        Directory.CreateDirectory(s2Folder);
        await CredentialFiles.WriteAsync(s2Folder, "refresh-alice-s2-parked", Token);
        await SupersededFamilyFile.WriteAsync(
            s2Folder,
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-alice-wsl-foreign").Fingerprint, harness.Clock.GetUtcNow()),
            Token);

        await harness.IdentifiedSlotAsync(Bob, Token);
        await CredentialFiles.WriteAsync(harness.FolderFor(Bob), "refresh-bob-parked", Token);
        harness.Side.OutgoingEmail = Alice;
        harness.Side.OutgoingRefreshToken = "refresh-alice-wsl-foreign";

        using WslSwitch wslSwitch = harness.Coordinator();
        Result<WslSwitchOutcome, SwitchRefusal> refused = await wslSwitch.SwitchToAsync(SideName.Wsl, WslSwitchHarness.Email(Bob), quarantineForeignFamily: false, Token);

        refused.IsFailure.ShouldBeTrue();
        refused.Error.ShouldBe(SwitchRefusal.ForeignFamily);
        File.Exists(Path.Combine(harness.FolderFor(Alice), CredentialFiles.FileName)).ShouldBeFalse();
        (await HolderRecordFile.ReadAsync(harness.FolderFor(Alice), Token))!.Side.ShouldBe(SideName.Windows);
    }

    private static LiveDirectorySwitch BuildWindowsSwitch(WslSwitchHarness harness)
    {
        SwitchOptions options = harness.Options;
        ClaudeStateFile stateFile = new(harness.StateFilePath);
        FileSystemCredentialPairStore pairs = new(harness.LiveDirectory, harness.Store, harness.Clock);
        ProfileFolderStore profiles = new(harness.Store, NullLogger<ProfileFolderStore>.Instance);
        SwitchJournal journal = new(harness.AppData);
        NoLoginsRunning logins = new();
        RecoveryFiles recovery = new(options, pairs, profiles, harness.Quota, NullLogger<RecoveryFiles>.Instance, harness.Clock);
        SharedStoreSlots slots = new(harness.Store, enabled: true, harness.Gate, logins, NullLogger<SharedStoreSlots>.Instance);
        ManagedLoginPolicyReader policy = new(Path.Combine(harness.Root, "missing-policy.json"), static () => null, static () => null);
        return new LiveDirectorySwitch(
            pairs,
            stateFile,
            profiles,
            journal,
            harness.Gate,
            logins,
            new StubAuthStatus(),
            policy,
            recovery,
            harness.Quota,
            slots,
            options,
            harness.Clock,
            NullLogger<LiveDirectorySwitch>.Instance);
    }

    private sealed class StubAuthStatus : IClaudeCliAuthStatus
    {
        public Task<Result<ClaudeAuthStatus, string>> ReadAsync(string? configDirectory, CancellationToken cancellationToken) =>
            Task.FromResult(Result<ClaudeAuthStatus, string>.Success(
                new ClaudeAuthStatus(LoggedIn: true, Email: null, AuthMethod: "claudeai", OrganizationName: null, SubscriptionType: "max", ProjectsDirectory: null)));
    }
}
