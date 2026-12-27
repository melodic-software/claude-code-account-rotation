using System.Text.Json;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Platform;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

internal sealed class PeerV2HandlerFixture : IDisposable
{
    private readonly PeerKeyMaterial _desktopKeys = PeerKeyMaterial.Generate();
    private readonly PeerKeyMaterial _laptopKeys = PeerKeyMaterial.Generate();
    private readonly PeerRegistry _localPeers = new([]);

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));

    public CredentialMutationGate Gate { get; } = new();

    public string Live => Path.Combine(Root, "live");

    public string AppData => Path.Combine(Root, "appdata");

    public string StatePath => Path.Combine(Root, ".claude.json");

    public EcdsaEcdhPeerCrypto DesktopCrypto => new(
        _desktopKeys,
        new Dictionary<MachineId, PeerPublicKeyBundle> { [MachineId.Parse("laptop-01").Value] = _laptopKeys.PublicBundle });

    public async Task WriteLiveAsync(string email, string refreshToken, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Live);
        await CredentialFiles.WriteAsync(Live, refreshToken, cancellationToken);
        await File.WriteAllTextAsync(StatePath, JsonSerializer.Serialize(new { oauthAccount = AppFactory.AccountJson(email) }), cancellationToken);
    }

    public PeerV2ImportHandler CreateHandler(TimeProvider clock, ClaudeStateFile? stateFile = null, ManagedLoginPolicyReader? policyReader = null)
    {
        string profiles = Path.Combine(Root, "profiles");
        Directory.CreateDirectory(AppData);
        Directory.CreateDirectory(profiles);
        SwitchOptions options = new(Live, StatePath, profiles, AppData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
        return new PeerV2ImportHandler(
            new EcdsaEcdhPeerCrypto(_laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [MachineId.Parse("desktop-01").Value] = _desktopKeys.PublicBundle }),
            new PeerV2ImportStorage(options, stateFile ?? new ClaudeStateFile(StatePath), Gate, _localPeers) { PolicyReader = policyReader },
            ConfigurationDefaults.ForUser(Root, AppData, Live),
            clock);
    }

    public void Dispose()
    {
        _localPeers.Dispose();
        Gate.Dispose();
        _laptopKeys.Dispose();
        _desktopKeys.Dispose();
        Directory.Delete(Root, recursive: true);
    }
}
