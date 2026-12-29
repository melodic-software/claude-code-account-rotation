using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Quota;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

public sealed class ParkedLoginSelectionTests
{
    private const string AlphaEmail = "alpha@example.com";
    private const string BetaEmail = "beta@example.com";
    private const string DefaultLogin = "refresh-beta-default";
    private const string SecondLogin = "refresh-beta-s2";
    private const string Expired = "expired";
    private const string Rejected = "rejected";
    private const string NeedsRecovery = "needs recovery";
    private const string LoginRunning = "login running";
    private const string Unreadable = "unreadable";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static AccountEmail Beta => AccountEmail.Parse(BetaEmail).Value;

    public static TheoryData<string, bool> FaultsInEitherSlot()
    {
        TheoryData<string, bool> cases = [];
        foreach (string fault in (string[])[Expired, Rejected, NeedsRecovery, LoginRunning, Unreadable])
        {
            cases.Add(fault, true);
            cases.Add(fault, false);
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(FaultsInEitherSlot))]
    public async Task PeerPullHandsOverTheHealthyLoginWhenTheOtherIsUnusable(string fault, bool faultInDefaultSlot)
    {
        ScriptedLogins logins = new();
        await using InProcessPeerMesh mesh = await CreateMeshAsync(logins);
        await ParkLoginsAsync(mesh, logins, defaultFault: faultInDefaultSlot ? fault : null, secondFault: faultInDefaultSlot ? null : fault);

        HandoffEndpointResult pulled = await PullAsync(mesh);

        pulled.StatusCode.ShouldBe(StatusCodes.Status200OK, pulled.Body.ToJsonString());
        pulled.Body["fingerprint"]!.GetValue<string>()
            .ShouldBe(CredentialFiles.Pair(faultInDefaultSlot ? SecondLogin : DefaultLogin).Fingerprint.Sha256Hex);
        File.Exists(Path.Combine(faultInDefaultSlot ? DefaultSlot(mesh) : SecondSlot(mesh), CredentialFiles.FileName)).ShouldBeTrue();
    }

    [Theory]
    [MemberData(nameof(FaultsInEitherSlot))]
    public async Task RemoteSwitchHandsOverTheHealthyLoginWhenTheOtherIsUnusable(string fault, bool faultInDefaultSlot)
    {
        ScriptedLogins logins = new();
        await using InProcessPeerMesh mesh = await CreateMeshAsync(logins);
        await ParkLoginsAsync(mesh, logins, defaultFault: faultInDefaultSlot ? fault : null, secondFault: faultInDefaultSlot ? null : fault);

        Result<RemoteSwitchOutcome, SwitchRefusal> switched = await SwitchLaptopAsync(mesh);

        switched.IsSuccess.ShouldBeTrue(switched.IsFailure ? switched.Error.ToString() : null);
        (await CredentialFiles.FingerprintAsync(mesh.Laptop.LiveDirectory, Token))
            .ShouldBe(CredentialFiles.Pair(faultInDefaultSlot ? SecondLogin : DefaultLogin).Fingerprint);
        File.Exists(Path.Combine(faultInDefaultSlot ? DefaultSlot(mesh) : SecondSlot(mesh), CredentialFiles.FileName)).ShouldBeTrue();
    }

    [Theory]
    [InlineData(Expired)]
    [InlineData(Rejected)]
    [InlineData(NeedsRecovery)]
    [InlineData(LoginRunning)]
    [InlineData(Unreadable)]
    public async Task PeersAreOfferedAnAccountOnlyWhileItHasAUsableLogin(string fault)
    {
        ScriptedLogins logins = new();
        await using InProcessPeerMesh mesh = await CreateMeshAsync(logins);
        PeerSynchronizer sync = mesh.Desktop.Services.GetRequiredService<PeerSynchronizer>();

        await ParkLoginsAsync(mesh, logins, defaultFault: fault, secondFault: null);
        (await sync.BuildLocalTelemetryAsync(Token)).ParkedPullableAccounts.ShouldBe([BetaEmail]);

        Directory.Delete(SecondSlot(mesh), recursive: true);
        (await sync.BuildLocalTelemetryAsync(Token)).ParkedPullableAccounts.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(Expired, SwitchRefusal.TargetLoginExpired)]
    [InlineData(Rejected, SwitchRefusal.TargetLoginExpired)]
    [InlineData(NeedsRecovery, SwitchRefusal.TargetStrandedInRecovery)]
    [InlineData(LoginRunning, SwitchRefusal.LoginInProgress)]
    [InlineData(Unreadable, SwitchRefusal.TargetHasNoCredentials)]
    public async Task AnUnusableOnlyLoginStaysParkedAndTheRefusalNamesTheCause(string fault, SwitchRefusal expected)
    {
        ScriptedLogins logins = new();
        await using InProcessPeerMesh mesh = await CreateMeshAsync(logins);
        await ParkLoginsAsync(mesh, logins, defaultFault: fault, secondFault: null);
        Directory.Delete(SecondSlot(mesh), recursive: true);

        HandoffEndpointResult pulled = await PullAsync(mesh);
        Result<RemoteSwitchOutcome, SwitchRefusal> switched = await SwitchLaptopAsync(mesh);

        pulled.StatusCode.ShouldBe(StatusCodes.Status409Conflict);
        pulled.Body["refusal"]!.GetValue<string>().ShouldBe("NoParkedFamilyAvailable");
        switched.IsFailure.ShouldBeTrue();
        switched.Error.ShouldBe(expected);
        File.Exists(Path.Combine(DefaultSlot(mesh), CredentialFiles.FileName)).ShouldBeTrue();
        (await CredentialFiles.FingerprintAsync(mesh.Laptop.LiveDirectory, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-alpha-laptop").Fingerprint);
    }

    private static string DefaultSlot(InProcessPeerMesh mesh) => Path.Combine(mesh.Desktop.ProfilesRoot, BetaEmail);

    private static string SecondSlot(InProcessPeerMesh mesh) =>
        Path.Combine(DefaultSlot(mesh), SessionFamilyStore.SessionsDirectoryName, "s2");

    private static async Task<InProcessPeerMesh> CreateMeshAsync(ScriptedLogins desktopLogins)
    {
        var mesh = InProcessPeerMesh.Create(desktop: new MeshSide(Overrides: services =>
            services.Replace(ServiceDescriptor.Singleton<ILoginSessionRunner>(desktopLogins))));
        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-desktop", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-laptop", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            static roster => roster.With(new RosterEntry(Beta)),
            Token);
        return mesh;
    }

    private static async Task ParkLoginsAsync(
        InProcessPeerMesh mesh,
        ScriptedLogins logins,
        string? defaultFault,
        string? secondFault)
    {
        await mesh.Desktop.ParkedProfileAsync(BetaEmail, DefaultLogin, Token);
        await CredentialFiles.WriteAsync(SecondSlot(mesh), SecondLogin, Token);
        await BreakAsync(mesh, logins, DefaultSlot(mesh), DefaultLogin, defaultFault);
        await BreakAsync(mesh, logins, SecondSlot(mesh), SecondLogin, secondFault);
    }

    private static async Task BreakAsync(
        InProcessPeerMesh mesh,
        ScriptedLogins logins,
        string slotPath,
        string refreshToken,
        string? fault)
    {
        string credentialPath = Path.Combine(slotPath, CredentialFiles.FileName);
        CredentialPair pair = CredentialFiles.Pair(refreshToken);
        switch (fault)
        {
            case Expired:
                JsonObject expired = CredentialFiles.Shape(refreshToken, loginExpiresAt: mesh.Desktop.Clock.GetUtcNow().AddMinutes(-1));
                await File.WriteAllTextAsync(credentialPath, expired.ToJsonString(), Token);
                break;
            case Rejected:
                mesh.Desktop.Services.GetRequiredService<QuotaState>().RecordLoginDead(Beta, pair.Fingerprint);
                break;
            case NeedsRecovery:
                (await mesh.Desktop.Services.GetRequiredService<RecoveryFiles>()
                    .WriteAsync(slotPath, pair.Fingerprint, CredentialFiles.Pair(refreshToken + "-rotated"), Token)).ShouldBeTrue();
                break;
            case LoginRunning:
                logins.Busy.Add(Path.GetFullPath(slotPath));
                break;
            case Unreadable:
                await File.WriteAllTextAsync(credentialPath, "{ not json", Token);
                break;
            default:
                fault.ShouldBeNull();
                break;
        }
    }

    private static Task<HandoffEndpointResult> PullAsync(InProcessPeerMesh mesh) =>
        mesh.Desktop.Services.GetRequiredService<ParkedFamilyHandover>().HandlePullRequestAsync(
            new AuthenticatedPeerContext(
                mesh.Desktop.Services.GetRequiredService<RemotePeerRegistry>().ForMachine(InProcessPeerMesh.LaptopId)!,
                "test-key"),
            new JsonObject { ["email"] = BetaEmail },
            Token);

    private static Task<Result<RemoteSwitchOutcome, SwitchRefusal>> SwitchLaptopAsync(InProcessPeerMesh mesh) =>
        mesh.Desktop.Services.GetRequiredService<RemotePeerSwitch>().SwitchToAsync(
            new TargetId(InProcessPeerMesh.LaptopId, InProcessPeerMesh.LocalSide),
            Beta,
            Token);
}
