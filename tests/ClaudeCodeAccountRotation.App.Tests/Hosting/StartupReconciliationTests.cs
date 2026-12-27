using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Hosting;

public sealed class StartupReconciliationTests
{
    private static async Task<bool> StartsHealthyAsync(AppFactory factory)
    {
        using HttpClient client = factory.CreateClient();
        using HttpResponseMessage health = await client.GetAsync(new Uri("/healthz", UriKind.Relative), TestContext.Current.CancellationToken);
        return health.IsSuccessStatusCode;
    }

    private static async Task<string> SeedReserveHolderAsync(AppFactory factory, string email, string refreshToken)
    {
        string folder = Path.Combine(factory.ProfilesRoot, email);
        await HolderRecordFile.WriteAsync(
            folder,
            new HolderRecord(new SideName("reserve"), CredentialFiles.Pair(refreshToken).Fingerprint, factory.Clock.GetUtcNow(), MachineId.Parse("laptop-01").Value),
            TestContext.Current.CancellationToken);
        return folder;
    }

    private static string ReserveTransitDirectory(AppFactory factory)
    {
        string directory = Path.Combine(factory.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, "laptop-01", "reserve");
        Directory.CreateDirectory(directory);
        return directory;
    }

    [Fact]
    public async Task AMalformedRecoveryFileDoesNotStopTheAppAndBecomesAWarning()
    {
        await using AppFactory factory = new();
        string recovery = Path.Combine(factory.AppData, "recovery");
        Directory.CreateDirectory(recovery);
        await File.WriteAllTextAsync(
            Path.Combine(recovery, "a@example.com.credentials.json"),
            "{ this is not a credential envelope",
            TestContext.Current.CancellationToken);

        (await StartsHealthyAsync(factory)).ShouldBeTrue();
        factory.Services.GetRequiredService<QuotaState>().RecoveryWarnings().ShouldNotBeEmpty();
        File.Exists(Path.Combine(recovery, "a@example.com.credentials.json")).ShouldBeFalse();
        Directory.GetFiles(Path.Combine(recovery, "stale")).Length.ShouldBe(1);
    }

    [Fact]
    public async Task StartupReconciliationRecoversOrphanedRemoteTransitClaimViaRemotePeerSwitch()
    {
        await using AppFactory factory = new();
        string mailbox = Path.Combine(
            factory.ProfilesRoot,
            FileSystemCredentialPairStore.TransitDirectoryName,
            "laptop-01",
            "windows");
        Directory.CreateDirectory(mailbox);
        string orphanPath = Path.Combine(mailbox, FileSystemCredentialPairStore.ClaimedFileName("b@example.com"));
        await File.WriteAllTextAsync(orphanPath, CredentialFiles.Shape("refresh-remote-orphan").ToJsonString(), TestContext.Current.CancellationToken);

        (await StartsHealthyAsync(factory)).ShouldBeTrue();
        File.Exists(orphanPath).ShouldBeFalse();
        Directory.Exists(mailbox).ShouldBeFalse();
        string restoredPath = Path.Combine(factory.ProfilesRoot, "b@example.com", FileSystemCredentialPairStore.FileName);
        File.Exists(restoredPath).ShouldBeTrue();
        (await StagedImportCredentialPairStore.ReadFreshAsync(restoredPath, TestContext.Current.CancellationToken))!
            .Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-remote-orphan").Fingerprint);
    }

    [Fact]
    public async Task StartupReconciliationRecoversStrandedPeerV2PendingPatchAndUnblocksLocalSwitch()
    {
        await using AppFactory factory = new();
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-b", TestContext.Current.CancellationToken);
        await factory.WriteStateFileAsync("a@example.com", TestContext.Current.CancellationToken);
        await factory.ParkedProfileAsync("c@example.com", "refresh-c", TestContext.Current.CancellationToken);

        SideName localSide = PeerV2ImportHandler.LocalSideName;
        PeerV2PendingPatchStore store = new(factory.AppData);
        await store.WriteAsync(
            new PeerV2PendingPatch(
                new AccountEmail("b@example.com"),
                localSide,
                CredentialFiles.Pair("refresh-b").Fingerprint,
                AppFactory.AccountJson("b@example.com"),
                new AccountEmail("a@example.com"))
            {
                Caller = MachineId.Parse("desktop-01").Value,
                OutgoingFingerprint = CredentialFiles.Pair("refresh-a").Fingerprint,
                Swapped = true,
            },
            TestContext.Current.CancellationToken);

        (await StartsHealthyAsync(factory)).ShouldBeTrue();
        store.Exists.ShouldBeFalse();
        (await new ClaudeStateFile(factory.StateFilePath).ReadAccountBlockAsync(TestContext.Current.CancellationToken))!
            .Email!.Value.Value.ShouldBe("b@example.com");

        LiveDirectorySwitch localSwitch = factory.Services.GetRequiredService<LiveDirectorySwitch>();
        Result<SwitchOutcome, SwitchRefusal> switched =
            await localSwitch.SwitchToAsync(new AccountEmail("c@example.com"), TestContext.Current.CancellationToken);
        switched.IsSuccess.ShouldBeTrue(switched.IsFailure ? switched.Error.ToString() : null);
    }

    [Fact]
    public async Task CorruptPeerPendingPatchAndRemoteJournalDoNotCrashHostStartup()
    {
        await using AppFactory factory = new();
        string stateDir = Path.Combine(factory.AppData, "state");
        Directory.CreateDirectory(stateDir);
        await File.WriteAllTextAsync(Path.Combine(stateDir, "peer-v2-pending-patch.json"), "{corrupt", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(stateDir, "remote-switch-journal.json"), "{corrupt", TestContext.Current.CancellationToken);

        (await StartsHealthyAsync(factory)).ShouldBeTrue();
    }

    [Fact]
    public async Task TruncatedStateFileDuringReceiptBackfillDoesNotCrashHostStartup()
    {
        await using AppFactory factory = new(sharedStore: true);
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-live", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(factory.StateFilePath, "{truncated", TestContext.Current.CancellationToken);
        PeerV2ImportReceiptStore receiptStore = new(factory.AppData);
        await receiptStore.RecordAsync(
            new PeerV2ImportReceipt(
                MachineId.Parse("desktop-01").Value,
                new AccountEmail("a@example.com"),
                PeerV2ImportHandler.LocalSideName,
                CredentialFiles.Pair("refresh-live").Fingerprint,
                null,
                null,
                null,
                factory.Clock.GetUtcNow()),
            TestContext.Current.CancellationToken);

        (await StartsHealthyAsync(factory)).ShouldBeTrue();
    }

    [Fact]
    public async Task ATornParkedCredentialFileDoesNotStopTheAppAndIsLeftInPlace()
    {
        await using AppFactory factory = new();
        string folder = await factory.ParkedProfileAsync("a@example.com", "refresh-a", TestContext.Current.CancellationToken);
        string credentials = Path.Combine(folder, CredentialFiles.FileName);
        await File.WriteAllTextAsync(credentials, "{", TestContext.Current.CancellationToken);

        (await StartsHealthyAsync(factory)).ShouldBeTrue();
        (await File.ReadAllTextAsync(credentials, TestContext.Current.CancellationToken)).ShouldBe("{");
        factory.Logs.Lines.ShouldContain(line => line.Contains("unreadable credential file", StringComparison.Ordinal));
        string quarantine = Path.Combine(factory.AppData, "quarantine");
        if (Directory.Exists(quarantine))
        {
            Directory.GetFiles(quarantine, "*", SearchOption.AllDirectories).ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task AHeldMutationGateDoesNotStopStartup()
    {
        using CredentialMutationGate gate = new();
        await using AppFactory factory = new();
        using IDisposable permit = await gate.AcquireAsync(TimeSpan.Zero, CancellationToken.None);
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton(gate));

        (await StartsHealthyAsync(factory)).ShouldBeTrue();
        factory.Logs.Lines.ShouldContain(line => line.Contains("startup reconciliation did not run", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AHeldMutationGateDefersTheLegacyReserveCleanupAndTheStagingSweep()
    {
        using CredentialMutationGate gate = new();
        await using AppFactory factory = new();
        using IDisposable permit = await gate.AcquireAsync(TimeSpan.Zero, CancellationToken.None);
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton(gate));

        (await StartsHealthyAsync(factory)).ShouldBeTrue();
        factory.Logs.Lines.ShouldContain(line => line.Contains("legacy travel-reserve cleanup did not run", StringComparison.Ordinal));
        factory.Logs.Lines.ShouldContain(line => line.Contains("login staging sweep did not run", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AHeldMutationGateLeavesAStrandedPairWhereItIs()
    {
        using CredentialMutationGate gate = new();
        await using AppFactory factory = new();
        string folder = await factory.ParkedProfileAsync("a@example.com", "refresh-stranded", TestContext.Current.CancellationToken);
        string recovery = Path.Combine(factory.AppData, "recovery");
        Directory.CreateDirectory(recovery);
        JsonObject envelope = new()
        {
            ["folder"] = folder,
            ["expectedFingerprint"] = RefreshTokenFingerprint.FromRefreshToken("refresh-stranded").Sha256Hex,
            ["pair"] = CredentialFiles.Shape("refresh-rotated"),
        };
        string recoveryFile = Path.Combine(recovery, "a@example.com.credentials.json");
        await File.WriteAllTextAsync(recoveryFile, envelope.ToJsonString(), TestContext.Current.CancellationToken);
        using IDisposable permit = await gate.AcquireAsync(TimeSpan.Zero, CancellationToken.None);
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton(gate));

        (await StartsHealthyAsync(factory)).ShouldBeTrue();
        File.Exists(recoveryFile).ShouldBeTrue();
        (await File.ReadAllTextAsync(Path.Combine(folder, CredentialFiles.FileName), TestContext.Current.CancellationToken))
            .ShouldContain("refresh-stranded");
        factory.Logs.Lines.ShouldContain(line => line.Contains("startup recovery did not run", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACacheFilePresentAtStartPopulatesTheCardAsCached()
    {
        await using AppFactory factory = new();
        await factory.WriteStateFileAsync("live@example.com", TestContext.Current.CancellationToken);
        await factory.ParkedProfileAsync(Parked, "refresh-a", TestContext.Current.CancellationToken);
        DateTimeOffset captured = factory.Clock.GetUtcNow().AddHours(-2);
        string state = Path.Combine(factory.AppData, "state");
        Directory.CreateDirectory(state);
        await File.WriteAllTextAsync(
            Path.Combine(state, "usage-cache.json"),
            Cached(captured, factory.Clock.GetUtcNow().AddHours(3)).ToJsonString(),
            TestContext.Current.CancellationToken);

        using HttpClient client = factory.CreateClient();
        JsonElement dashboard = await client.GetFromJsonAsync<JsonElement>(
            new Uri("/api/dashboard", UriKind.Relative),
            TestContext.Current.CancellationToken);

        JsonElement card = dashboard.GetProperty("accounts").EnumerateArray()
            .Single(account => account.GetProperty("email").GetString() == Parked);
        JsonElement usage = card.GetProperty("usage");
        usage.GetProperty("source").GetString().ShouldBe("cached");
        usage.GetProperty("capturedAt").GetDateTimeOffset().ShouldBe(captured);
        usage.GetProperty("limits")[0].GetProperty("percent").GetDouble().ShouldBe(43);
    }

    [Fact]
    public async Task StartupReconciliationQuarantinesOrphanedLoginStagingCredentialsAndCleansEmptyFolders()
    {
        await using AppFactory factory = new();
        string stagingRoot = Path.Combine(factory.ProfilesRoot, SessionFamilyStore.LoginStagingDirectoryName);
        string orphanWithCreds = Path.Combine(stagingRoot, "alice@example.com-s2-crashed1");
        string orphanEmpty = Path.Combine(stagingRoot, "alice@example.com-s3-crashed2");
        Directory.CreateDirectory(orphanWithCreds);
        Directory.CreateDirectory(orphanEmpty);
        await CredentialFiles.WriteAsync(orphanWithCreds, "refresh-orphan-staged", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(orphanEmpty, ".claude.json"), "{}", TestContext.Current.CancellationToken);

        (await StartsHealthyAsync(factory)).ShouldBeTrue();
        Directory.Exists(orphanWithCreds).ShouldBeFalse();
        Directory.Exists(orphanEmpty).ShouldBeFalse();
        string supersededQuarantine = Path.Combine(factory.AppData, "quarantine", "superseded");
        Directory.Exists(supersededQuarantine).ShouldBeTrue();
        string[] quarantinedFiles = Directory.GetFiles(supersededQuarantine, CredentialFiles.FileName, SearchOption.AllDirectories);
        quarantinedFiles.Length.ShouldBe(1);
        (await File.ReadAllTextAsync(quarantinedFiles[0], TestContext.Current.CancellationToken)).ShouldContain("refresh-orphan-staged");
    }

    [Fact]
    public async Task StartupReconciliationCleansLegacyTravelReserveMarkersAndRestoresStrandedReservePairs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using AppFactory factory = new(sharedStore: true);

        string reserveFolder = await SeedReserveHolderAsync(factory, "reserve@example.com", "refresh-res");
        await File.WriteAllTextAsync(Path.Combine(reserveFolder, "reserve-lease.json"), """{"primaryMachine":"desktop-01"}""", ct);

        string strandedTransitDir = ReserveTransitDirectory(factory);
        string strandedTransitFile = Path.Combine(strandedTransitDir, FileSystemCredentialPairStore.ClaimedFileName("stranded@example.com"));
        await File.WriteAllTextAsync(strandedTransitFile, CredentialFiles.Shape("refresh-stranded-res").ToJsonString(), ct);

        string wslFolder = Path.Combine(factory.ProfilesRoot, "wsl@example.com");
        Directory.CreateDirectory(wslFolder);
        await HolderRecordFile.WriteAsync(
            wslFolder,
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-wsl").Fingerprint, factory.Clock.GetUtcNow()),
            ct);

        (await StartsHealthyAsync(factory)).ShouldBeTrue();

        File.Exists(Path.Combine(reserveFolder, "reserve-lease.json")).ShouldBeFalse();
        (await HolderRecordFile.ReadAsync(reserveFolder, ct)).ShouldBeNull();
        File.Exists(strandedTransitFile).ShouldBeFalse();
        File.Exists(Path.Combine(factory.ProfilesRoot, "stranded@example.com", FileSystemCredentialPairStore.FileName)).ShouldBeTrue();

        HolderRecord? wslHolder = await HolderRecordFile.ReadAsync(wslFolder, ct);
        wslHolder.ShouldNotBeNull();
        wslHolder.Side.ShouldBe(SideName.Wsl);
    }

    [Fact]
    public async Task StartupReconciliationSkipsClaimedLegacyReserveTransitWhenReserveHolderExists()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using AppFactory factory = new(sharedStore: true);

        string reserveFolder = await SeedReserveHolderAsync(factory, "checkout@example.com", "refresh-edge-held");

        string transitDir = ReserveTransitDirectory(factory);
        string claimedFile = Path.Combine(transitDir, FileSystemCredentialPairStore.ClaimedFileName("checkout@example.com"));
        await File.WriteAllTextAsync(claimedFile, CredentialFiles.Shape("refresh-edge-held").ToJsonString(), ct);

        (await StartsHealthyAsync(factory)).ShouldBeTrue();

        File.Exists(Path.Combine(reserveFolder, FileSystemCredentialPairStore.FileName)).ShouldBeFalse(
            "an unacknowledged checkout with a reserve holder must not re-park a refresh token still held by the edge");
        File.Exists(claimedFile).ShouldBeTrue();
        (await HolderRecordFile.ReadAsync(reserveFolder, ct)).ShouldNotBeNull();
        factory.Logs.Lines.ShouldContain(line => line.Contains("unacknowledged", StringComparison.OrdinalIgnoreCase)
            || line.Contains("reconcile manually", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task StartupReconciliationPrefersValidIncomingExportOverClaimedLegacyReserveTransitAndQuarantinesClaim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using AppFactory factory = new(sharedStore: true);

        string slotFolder = await SeedReserveHolderAsync(factory, "checkin@example.com", "refresh-old-claim");

        string transitDir = ReserveTransitDirectory(factory);
        string claimedFile = Path.Combine(transitDir, FileSystemCredentialPairStore.ClaimedFileName("checkin@example.com"));
        string incomingFile = claimedFile + FileSystemCredentialPairStore.IncomingSuffix;
        await File.WriteAllTextAsync(claimedFile, CredentialFiles.Shape("refresh-old-claim").ToJsonString(), ct);
        await File.WriteAllTextAsync(incomingFile, CredentialFiles.Shape("refresh-new-incoming").ToJsonString(), ct);

        (await StartsHealthyAsync(factory)).ShouldBeTrue();

        string slotPairPath = Path.Combine(slotFolder, FileSystemCredentialPairStore.FileName);
        File.Exists(slotPairPath).ShouldBeTrue();
        (await StagedImportCredentialPairStore.ReadFreshAsync(slotPairPath, ct))!
            .Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-new-incoming").Fingerprint);

        File.Exists(incomingFile).ShouldBeFalse();
        File.Exists(claimedFile).ShouldBeFalse();
        (await HolderRecordFile.ReadAsync(slotFolder, ct)).ShouldBeNull();

        string supersededDir = Path.Combine(factory.AppData, "quarantine", "superseded");
        string[] quarantined = Directory.GetFiles(supersededDir, FileSystemCredentialPairStore.FileName, SearchOption.AllDirectories);
        quarantined.Length.ShouldBe(1);
        (await StagedImportCredentialPairStore.ReadFreshAsync(quarantined[0], ct))!
            .Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-old-claim").Fingerprint);
    }

    [Fact]
    public async Task StartupReconciliationDoesNotOverwriteExistingParkedPairWithLegacyReserveTransit()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using AppFactory factory = new(sharedStore: true);

        string slotFolder = await factory.ParkedProfileAsync("conflict@example.com", "refresh-parked-winner", ct);
        string transitDir = ReserveTransitDirectory(factory);
        string transitFile = Path.Combine(transitDir, FileSystemCredentialPairStore.ClaimedFileName("conflict@example.com") + FileSystemCredentialPairStore.IncomingSuffix);
        await File.WriteAllTextAsync(transitFile, CredentialFiles.Shape("refresh-transit-loser").ToJsonString(), ct);

        (await StartsHealthyAsync(factory)).ShouldBeTrue();

        string slotPairPath = Path.Combine(slotFolder, FileSystemCredentialPairStore.FileName);
        (await StagedImportCredentialPairStore.ReadFreshAsync(slotPairPath, ct))!
            .Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-parked-winner").Fingerprint);
        File.Exists(transitFile).ShouldBeTrue();
    }

    [Fact]
    public async Task StartupReconciliationHandlesCorruptIncomingAlongsideValidClaimDependingOnReserveHolder()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using AppFactory factory = new(sharedStore: true);

        string transitDir = ReserveTransitDirectory(factory);

        string heldSlot = await SeedReserveHolderAsync(factory, "held-corrupt@example.com", "refresh-held-claim");
        string heldClaim = Path.Combine(transitDir, FileSystemCredentialPairStore.ClaimedFileName("held-corrupt@example.com"));
        string heldCorruptIncoming = heldClaim + FileSystemCredentialPairStore.IncomingSuffix;
        await File.WriteAllTextAsync(heldClaim, CredentialFiles.Shape("refresh-held-claim").ToJsonString(), ct);
        await File.WriteAllTextAsync(heldCorruptIncoming, "{not valid json", ct);

        string fallbackSlot = Path.Combine(factory.ProfilesRoot, "fallback-corrupt@example.com");
        Directory.CreateDirectory(fallbackSlot);
        string fallbackClaim = Path.Combine(transitDir, FileSystemCredentialPairStore.ClaimedFileName("fallback-corrupt@example.com"));
        string fallbackCorruptIncoming = fallbackClaim + FileSystemCredentialPairStore.IncomingSuffix;
        await File.WriteAllTextAsync(fallbackClaim, CredentialFiles.Shape("refresh-fallback-claim").ToJsonString(), ct);
        await File.WriteAllTextAsync(fallbackCorruptIncoming, "{not valid json", ct);

        (await StartsHealthyAsync(factory)).ShouldBeTrue();

        File.Exists(Path.Combine(heldSlot, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();
        File.Exists(heldClaim).ShouldBeTrue();
        File.Exists(heldCorruptIncoming).ShouldBeTrue();
        (await HolderRecordFile.ReadAsync(heldSlot, ct)).ShouldNotBeNull();
        factory.Logs.Lines.ShouldContain(line => line.Contains("held-corrupt@example.com", StringComparison.OrdinalIgnoreCase)
            && (line.Contains("unacknowledged", StringComparison.OrdinalIgnoreCase)
                || line.Contains("reconcile manually", StringComparison.OrdinalIgnoreCase)));

        string fallbackPairPath = Path.Combine(fallbackSlot, FileSystemCredentialPairStore.FileName);
        File.Exists(fallbackPairPath).ShouldBeTrue();
        (await StagedImportCredentialPairStore.ReadFreshAsync(fallbackPairPath, ct))!
            .Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-fallback-claim").Fingerprint);
        File.Exists(fallbackClaim).ShouldBeFalse();
        File.Exists(fallbackCorruptIncoming).ShouldBeFalse();
        string quarantinedCorrupt = Path.Combine(
            factory.AppData,
            "quarantine",
            "superseded",
            "fallback-corrupt@example.com",
            "legacy-reserve",
            Path.GetFileName(fallbackCorruptIncoming));
        File.Exists(quarantinedCorrupt).ShouldBeTrue();
    }

    [Fact]
    public async Task StartupReconciliationRestoresSecondaryFamilyAndReturningExportLegacyReserveTransitFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using AppFactory factory = new(sharedStore: true);

        string machineReserveDir = ReserveTransitDirectory(factory);
        string directReserveDir = Path.Combine(factory.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, "reserve");
        Directory.CreateDirectory(directReserveDir);

        string secondaryTransit = Path.Combine(machineReserveDir, FileSystemCredentialPairStore.ClaimedFileName("alice@example.com~s2"));
        await File.WriteAllTextAsync(secondaryTransit, CredentialFiles.Shape("refresh-s2-stranded").ToJsonString(), ct);

        string returningExport = Path.Combine(directReserveDir, FileSystemCredentialPairStore.ClaimedFileName("bob@example.com") + FileSystemCredentialPairStore.IncomingSuffix);
        await File.WriteAllTextAsync(returningExport, CredentialFiles.Shape("refresh-bob-export").ToJsonString(), ct);

        string malformed = Path.Combine(directReserveDir, "not-an-email" + FileSystemCredentialPairStore.FileName);
        await File.WriteAllTextAsync(malformed, CredentialFiles.Shape("refresh-ignored").ToJsonString(), ct);

        (await StartsHealthyAsync(factory)).ShouldBeTrue();

        string expectedSecondary = Path.Combine(factory.ProfilesRoot, "alice@example.com", SessionFamilyStore.SessionsDirectoryName, "s2", FileSystemCredentialPairStore.FileName);
        string expectedBob = Path.Combine(factory.ProfilesRoot, "bob@example.com", FileSystemCredentialPairStore.FileName);

        File.Exists(expectedSecondary).ShouldBeTrue();
        File.Exists(secondaryTransit).ShouldBeFalse();
        Directory.Exists(Path.Combine(factory.ProfilesRoot, "alice@example.com~s2")).ShouldBeFalse();

        File.Exists(expectedBob).ShouldBeTrue();
        File.Exists(returningExport).ShouldBeFalse();

        File.Exists(malformed).ShouldBeTrue();
        Directory.Exists(Path.Combine(factory.ProfilesRoot, "not-an-email")).ShouldBeFalse();
    }

    [Fact]
    public async Task SharedStoreSlotsIsEnabledWhenRemotePeersAreConfiguredEvenIfStoreSharedIsFalse()
    {
        using var remoteKeys = PeerKeyMaterial.Generate();
        await using AppFactory factory = new(sharedStore: false);
        factory.ConfigureMachine(MachineId.Parse("laptop-01").Value, "Laptop");
        factory.EditConfiguration(raw => raw["remotePeers"] = new JsonArray(new JsonObject
        {
            ["machine"] = "desktop-01",
            ["label"] = "Desktop",
            ["transport"] = "directMesh",
            ["baseUrl"] = "https://100.64.0.10:48215/",
            ["pinnedPublicKey"] = remoteKeys.PublicBundle.ToPinnedString(),
            ["scope"] = "fullOperator",
            ["sides"] = new JsonArray("windows", "wsl"),
        }));

        (await StartsHealthyAsync(factory)).ShouldBeTrue();
        factory.Services.GetRequiredService<SharedStoreSlots>().Enabled.ShouldBeTrue();
    }

    private const string Parked = "a@example.com";

    private static JsonObject Cached(DateTimeOffset capturedAt, DateTimeOffset resetsAt) => new()
    {
        [Parked] = new JsonObject
        {
            ["capturedAt"] = capturedAt.ToString("o", CultureInfo.InvariantCulture),
            ["source"] = "OnDemandRefresh",
            ["limits"] = new JsonArray(new JsonObject
            {
                ["rawKind"] = "session",
                ["kind"] = "Session",
                ["percent"] = 43,
                ["resetsAt"] = resetsAt.ToString("o", CultureInfo.InvariantCulture),
                ["isActive"] = true,
            }),
            ["extraUsage"] = null,
        },
    };
}
