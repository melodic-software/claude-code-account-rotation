using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

public sealed class PeerSyncRemoteHolderCleanupTests
{
    private const string MusicEmail = "music@example.com";
    private const string LoopsEmail = "loops@example.com";
    private const string LocalEmail = "local@example.com";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SyncDropsStaleRemoteHoldersAndPrunesEmptySecondarySlotWhenPeerMovesOn()
    {
        await using var mesh = InProcessPeerMesh.Create();

        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-local-desk", Token);
        await mesh.Desktop.WriteStateFileAsync(LocalEmail, Token);
        string deskLocalFolder = Path.Combine(mesh.Desktop.ProfilesRoot, LocalEmail);
        Directory.CreateDirectory(deskLocalFolder);
        await HolderRecordFile.WriteAsync(
            deskLocalFolder,
            new HolderRecord(SideName.Windows, CredentialFiles.Pair("refresh-local-desk").Fingerprint, mesh.Desktop.Clock.GetUtcNow()),
            Token);

        string deskMusicDefault = Path.Combine(mesh.Desktop.ProfilesRoot, MusicEmail);
        string deskMusicS2 = Path.Combine(deskMusicDefault, SessionFamilyStore.SessionsDirectoryName, "s2");
        string deskMusicS3 = Path.Combine(deskMusicDefault, SessionFamilyStore.SessionsDirectoryName, "s3");
        Directory.CreateDirectory(deskMusicS2);
        Directory.CreateDirectory(deskMusicS3);
        await HolderRecordFile.WriteAsync(
            deskMusicDefault,
            new HolderRecord(PeerV2ImportHandler.LocalSideName, CredentialFiles.Pair("refresh-music-win").Fingerprint, mesh.Desktop.Clock.GetUtcNow(), InProcessPeerMesh.LaptopId),
            Token);
        await HolderRecordFile.WriteAsync(
            deskMusicS2,
            new HolderRecord(PeerV2ImportHandler.LocalSideName, CredentialFiles.Pair("refresh-music-win-2").Fingerprint, mesh.Desktop.Clock.GetUtcNow(), InProcessPeerMesh.LaptopId, SessionFamilyId.Parse("s2").Value),
            Token);
        await HolderRecordFile.WriteAsync(
            deskMusicS3,
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-music-wsl").Fingerprint, mesh.Desktop.Clock.GetUtcNow(), InProcessPeerMesh.LaptopId, SessionFamilyId.Parse("s3").Value),
            Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-loops-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(LoopsEmail, Token);
        mesh.AdvanceClocks(TimeSpan.FromSeconds(5));

        PeerSyncService desktopSync = mesh.Desktop.Services.GetRequiredService<PeerSyncService>();
        PeerSyncOutcome outcome = await desktopSync.SyncPeerAsync(InProcessPeerMesh.LaptopId, Token);
        outcome.Synced.ShouldBeTrue(outcome.Error);

        (await HolderRecordFile.ReadAsync(deskMusicDefault, Token)).ShouldBeNull();
        Directory.Exists(deskMusicS2).ShouldBeFalse();
        (await HolderRecordFile.ReadAsync(deskLocalFolder, Token)).ShouldNotBeNull();
        HolderRecord? s3StillHeld = await HolderRecordFile.ReadAsync(deskMusicS3, Token);
        s3StillHeld.ShouldNotBeNull("wsl was not reported online by laptop in this mesh, so its remote holder must stay");
    }

    [Fact]
    public async Task SyncPreservesRemoteHolderWhilePeerStillHoldsAccountOrRemoteSwitchJournalIsOpen()
    {
        await using var mesh = InProcessPeerMesh.Create();

        string deskMusicDefault = Path.Combine(mesh.Desktop.ProfilesRoot, MusicEmail);
        Directory.CreateDirectory(deskMusicDefault);
        await HolderRecordFile.WriteAsync(
            deskMusicDefault,
            new HolderRecord(PeerV2ImportHandler.LocalSideName, CredentialFiles.Pair("refresh-music-lap").Fingerprint, mesh.Desktop.Clock.GetUtcNow(), InProcessPeerMesh.LaptopId),
            Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-music-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(MusicEmail, Token);

        PeerSyncService desktopSync = mesh.Desktop.Services.GetRequiredService<PeerSyncService>();
        (await desktopSync.SyncPeerAsync(InProcessPeerMesh.LaptopId, Token)).Synced.ShouldBeTrue();
        (await HolderRecordFile.ReadAsync(deskMusicDefault, Token)).ShouldNotBeNull();

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-loops-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(LoopsEmail, Token);

        RemoteSwitchJournal journal = mesh.Desktop.Services.GetRequiredService<RemoteSwitchJournal>();
        await journal.WriteAsync(
            new RemoteSwitchJournalEntry(
                new TargetId(InProcessPeerMesh.LaptopId, PeerV2ImportHandler.LocalSideName),
                new RemoteSwitchSlotRef(new AccountEmail(LoopsEmail), CredentialFiles.Pair("refresh-loops-lap").Fingerprint, Path.Combine(mesh.Desktop.ProfilesRoot, LoopsEmail), null),
                null,
                WslSwitchStep.Claimed,
                mesh.Desktop.Clock.GetUtcNow()),
            Token);

        (await desktopSync.SyncPeerAsync(InProcessPeerMesh.LaptopId, Token)).Synced.ShouldBeTrue();
        (await HolderRecordFile.ReadAsync(deskMusicDefault, Token)).ShouldNotBeNull("open remote switch journal must defer remote holder cleanup");

        await journal.ClearAsync(Token);
        mesh.AdvanceClocks(TimeSpan.FromSeconds(5));
        (await desktopSync.SyncPeerAsync(InProcessPeerMesh.LaptopId, Token)).Synced.ShouldBeTrue();
        (await HolderRecordFile.ReadAsync(deskMusicDefault, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task SyncPreservesRemoteHolderCreatedAtOrAfterSyncRequestStartedAndOnInboundPush()
    {
        await using var mesh = InProcessPeerMesh.Create();

        string deskMusicDefault = Path.Combine(mesh.Desktop.ProfilesRoot, MusicEmail);
        Directory.CreateDirectory(deskMusicDefault);
        DateTimeOffset holderSince = mesh.Desktop.Clock.GetUtcNow();
        await HolderRecordFile.WriteAsync(
            deskMusicDefault,
            new HolderRecord(PeerV2ImportHandler.LocalSideName, CredentialFiles.Pair("refresh-music-lap").Fingerprint, holderSince, InProcessPeerMesh.LaptopId),
            Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-loops-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(LoopsEmail, Token);

        PeerSyncService laptopSync = mesh.Laptop.Services.GetRequiredService<PeerSyncService>();
        (await laptopSync.SyncPeerAsync(InProcessPeerMesh.DesktopId, Token)).Synced.ShouldBeTrue();
        (await HolderRecordFile.ReadAsync(deskMusicDefault, Token)).ShouldNotBeNull();

        PeerSyncService desktopSync = mesh.Desktop.Services.GetRequiredService<PeerSyncService>();
        (await desktopSync.SyncPeerAsync(InProcessPeerMesh.LaptopId, Token)).Synced.ShouldBeTrue();
        (await HolderRecordFile.ReadAsync(deskMusicDefault, Token)).ShouldNotBeNull();

        mesh.AdvanceClocks(TimeSpan.FromSeconds(1));
        (await desktopSync.SyncPeerAsync(InProcessPeerMesh.LaptopId, Token)).Synced.ShouldBeTrue();
        (await HolderRecordFile.ReadAsync(deskMusicDefault, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task SyncStartedWhileRemoteSwitchJournalIsOpenNeverDropsCompletedHolderAfterJournalClears()
    {
        await using var mesh = InProcessPeerMesh.Create();

        string deskMusicDefault = Path.Combine(mesh.Desktop.ProfilesRoot, MusicEmail);
        Directory.CreateDirectory(deskMusicDefault);
        DateTimeOffset claimTime = mesh.Desktop.Clock.GetUtcNow();
        await HolderRecordFile.WriteAsync(
            deskMusicDefault,
            new HolderRecord(PeerV2ImportHandler.LocalSideName, CredentialFiles.Pair("refresh-music-claimed").Fingerprint, claimTime, InProcessPeerMesh.LaptopId),
            Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-loops-precommit", Token);
        await mesh.Laptop.WriteStateFileAsync(LoopsEmail, Token);

        RemoteSwitchJournal journal = mesh.Desktop.Services.GetRequiredService<RemoteSwitchJournal>();
        await journal.WriteAsync(
            new RemoteSwitchJournalEntry(
                new TargetId(InProcessPeerMesh.LaptopId, PeerV2ImportHandler.LocalSideName),
                new RemoteSwitchSlotRef(new AccountEmail(MusicEmail), CredentialFiles.Pair("refresh-music-claimed").Fingerprint, deskMusicDefault, null),
                null,
                WslSwitchStep.Claimed,
                claimTime),
            Token);

        mesh.AdvanceClocks(TimeSpan.FromSeconds(2));
        string journalPath = Path.Combine(mesh.Desktop.AppData, "state", "remote-switch-journal.json");
        File.Exists(journalPath).ShouldBeTrue();
        bool clearedDuringSync = false;
        mesh.InterceptOperation = (_, op) =>
        {
            if (op == "POST /api/peer/v2/sync" && !clearedDuringSync)
            {
                clearedDuringSync = true;
                File.Delete(journalPath);
            }

            return null;
        };

        PeerSyncService desktopSync = mesh.Desktop.Services.GetRequiredService<PeerSyncService>();
        PeerSyncOutcome synced = await desktopSync.SyncPeerAsync(InProcessPeerMesh.LaptopId, Token);
        synced.Synced.ShouldBeTrue(synced.Error);
        clearedDuringSync.ShouldBeTrue();
        (await HolderRecordFile.ReadAsync(deskMusicDefault, Token))
            .ShouldNotBeNull("a sync started while a remote hand-off journal was open must never drop the holder after the journal clears");
    }

    [Fact]
    public async Task ProbePeerContinuesAndSkipsRemoteHolderReconciliationWhenRemoteSwitchJournalIsCorrupt()
    {
        await using var mesh = InProcessPeerMesh.Create();

        string deskMusicDefault = Path.Combine(mesh.Desktop.ProfilesRoot, MusicEmail);
        Directory.CreateDirectory(deskMusicDefault);
        await HolderRecordFile.WriteAsync(
            deskMusicDefault,
            new HolderRecord(PeerV2ImportHandler.LocalSideName, CredentialFiles.Pair("refresh-music-held").Fingerprint, mesh.Desktop.Clock.GetUtcNow(), InProcessPeerMesh.LaptopId),
            Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-loops-live", Token);
        await mesh.Laptop.WriteStateFileAsync(LoopsEmail, Token);

        mesh.AdvanceClocks(TimeSpan.FromSeconds(5));
        string stateDir = Path.Combine(mesh.Desktop.AppData, "state");
        Directory.CreateDirectory(stateDir);
        await File.WriteAllTextAsync(Path.Combine(stateDir, "remote-switch-journal.json"), "{corrupt-json", Token);

        PeerSyncService desktopSync = mesh.Desktop.Services.GetRequiredService<PeerSyncService>();
        PeerProbeOutcome probed = await desktopSync.ProbePeerAsync(InProcessPeerMesh.LaptopId, Token);

        probed.Reachable.ShouldBeTrue(probed.Error);
        (await HolderRecordFile.ReadAsync(deskMusicDefault, Token))
            .ShouldNotBeNull("corrupt remote-switch-journal.json must fail closed for holder cleanup while still letting probes succeed");
    }

    [Fact]
    public async Task RemoteHandOffRestampsIncomingHolderSinceAtCompletion()
    {
        await using var mesh = InProcessPeerMesh.Create();

        await mesh.Desktop.ParkedProfileAsync(MusicEmail, "refresh-music-parked", Token);
        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-loops-live", Token);
        await mesh.Laptop.WriteStateFileAsync(LoopsEmail, Token);

        DateTimeOffset claimTime = mesh.Desktop.Clock.GetUtcNow();
        DateTimeOffset? completionTime = null;
        mesh.BeforeOperationAsync = (_, op, _) =>
        {
            if (op == "POST /api/peer/v2/import/commit")
            {
                mesh.AdvanceClocks(TimeSpan.FromSeconds(5));
                completionTime = mesh.Desktop.Clock.GetUtcNow();
            }

            return Task.CompletedTask;
        };

        RemotePeerSwitch coordinator = mesh.Desktop.Services.GetRequiredService<RemotePeerSwitch>();
        Result<RemoteSwitchOutcome, SwitchRefusal> switched = await coordinator.SwitchToAsync(
            new TargetId(InProcessPeerMesh.LaptopId, InProcessPeerMesh.LocalSide),
            new AccountEmail(MusicEmail),
            Token);

        switched.IsSuccess.ShouldBeTrue(switched.IsFailure ? switched.Error.ToString() : null);
        completionTime.ShouldNotBeNull();
        completionTime.Value.ShouldBeGreaterThan(claimTime);

        string deskMusicDefault = Path.Combine(mesh.Desktop.ProfilesRoot, MusicEmail);
        HolderRecord? holder = await HolderRecordFile.ReadAsync(deskMusicDefault, Token);
        holder.ShouldNotBeNull();
        holder.Since.ShouldBe(completionTime.Value);
        holder.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-music-parked").Fingerprint);
        holder.Machine.ShouldBe(InProcessPeerMesh.LaptopId);
        holder.Side.ShouldBe(InProcessPeerMesh.LocalSide);
        holder.SessionFamily.ShouldBeNull();
    }

    [Fact]
    public async Task DashboardOffersFleetPullEvenWhenLocalAccountHasHeldAwaySlot()
    {
        await using var mesh = InProcessPeerMesh.Create();

        AccountEmail loops = new(LoopsEmail);
        await mesh.Desktop.ParkedProfileAsync(LoopsEmail, "refresh-loops-desk-spare", Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(loops, "Loops", null, null, Paused: false, Notes: null)),
            Token);

        string lapLoopsDefault = Path.Combine(mesh.Laptop.ProfilesRoot, LoopsEmail);
        Directory.CreateDirectory(lapLoopsDefault);
        await HolderRecordFile.WriteAsync(
            lapLoopsDefault,
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-loops-wsl").Fingerprint, mesh.Laptop.Clock.GetUtcNow()),
            Token);

        PeerSyncService laptopSync = mesh.Laptop.Services.GetRequiredService<PeerSyncService>();
        PeerSyncOutcome synced = await laptopSync.SyncPeerAsync(InProcessPeerMesh.DesktopId, Token);
        synced.Synced.ShouldBeTrue(synced.Error);

        using HttpClient client = mesh.Laptop.CreateClient();
        JsonObject? dash = await client.GetFromJsonAsync<JsonObject>("/api/dashboard", Token);
        dash.ShouldNotBeNull();
        JsonObject loopsCard = dash["accounts"]!.AsArray()
            .Select(static node => node!.AsObject())
            .First(static card => card["email"]!.GetValue<string>() == LoopsEmail);

        loopsCard["heldAway"]!.GetValue<bool>().ShouldBeTrue();
        loopsCard["peerPullAvailableFrom"]!.GetValue<string>().ShouldBe("Desktop");
        loopsCard["canSwitchHere"]!.GetValue<bool>().ShouldBeTrue();
    }
}
