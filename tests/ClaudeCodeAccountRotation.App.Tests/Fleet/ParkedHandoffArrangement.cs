using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

internal static class ParkedHandoffArrangement
{
    private const string AlphaEmail = "alpha@example.com";
    private const string BetaEmail = "beta@example.com";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static string SourceHandoffRoot(AppFactory factory) =>
        Path.Combine(factory.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, ParkedFamilyHandoffService.HandoffTransitDirectoryName);

    public static string RequesterStagingRoot(AppFactory factory) =>
        Path.Combine(factory.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, ParkedFamilyHandoffService.RequesterStagingDirectoryName);

    public static string PendingAcksDirectory(AppFactory factory) =>
        Path.Combine(factory.AppData, "state", ParkedFamilyHandoffService.PendingAcksDirectoryName);

    public static async Task<string> ParkSpareBetaOnDesktopAsync(InProcessPeerMesh mesh, string refreshToken)
    {
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;
        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-desk", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        string betaFolder = await mesh.Desktop.ParkedProfileAsync(BetaEmail, refreshToken, Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha)).With(new RosterEntry(beta)),
            Token);
        return betaFolder;
    }

    public static async Task<AccountEmail> ArrangeSpareBetaOnDesktopAsync(InProcessPeerMesh mesh, string refreshToken)
    {
        _ = await ParkSpareBetaOnDesktopAsync(mesh, refreshToken);
        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        (await mesh.Laptop.Services.GetRequiredService<PeerSyncService>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();
        return AccountEmail.Parse(BetaEmail).Value;
    }

    public static Task WriteHandoffMetadataAsync(string stagingDir, string sourceSlotPath, string refreshToken, DateTimeOffset expired) =>
        AtomicJsonFile.WriteAsync(
            Path.Combine(stagingDir, "handoff.json"),
            new JsonObject
            {
                ["handoffId"] = Path.GetFileName(stagingDir),
                ["email"] = BetaEmail,
                ["requesterMachine"] = InProcessPeerMesh.LaptopId.Value,
                ["sourceSlotPath"] = sourceSlotPath,
                ["familyId"] = "default",
                ["fingerprint"] = CredentialFiles.Pair(refreshToken).Fingerprint.Sha256Hex,
                ["stagedAt"] = PeerSyncJson.FormatInstant(expired - TimeSpan.FromMinutes(1)),
                ["expiresAt"] = PeerSyncJson.FormatInstant(expired),
            },
            Token);

    public static void DropFirstPullAck(InProcessPeerMesh mesh)
    {
        bool dropped = false;
        mesh.DropOperation = (_, op) =>
        {
            bool drop = !dropped && op == "POST /api/peer/families/pull/ack";
            dropped |= drop;
            return drop;
        };
    }
}
