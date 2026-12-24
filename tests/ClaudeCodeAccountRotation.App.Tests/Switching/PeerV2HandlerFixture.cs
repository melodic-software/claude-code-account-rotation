using System.Text.Json;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

internal sealed class PeerV2HandlerFixture : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
    private readonly PeerKeyMaterial _desktopKeys = PeerKeyMaterial.Generate();
    private readonly PeerKeyMaterial _laptopKeys = PeerKeyMaterial.Generate();
    private readonly CredentialMutationGate _gate = new();
    private readonly PeerRegistry _localPeers = new([]);

    public string Live => Path.Combine(_root, "live");

    public string StatePath => Path.Combine(_root, ".claude.json");

    public EcdsaEcdhPeerCrypto DesktopCrypto => new(
        _desktopKeys,
        new Dictionary<MachineId, PeerPublicKeyBundle> { [MachineId.Parse("laptop-01").Value] = _laptopKeys.PublicBundle });

    public async Task WriteLiveAsync(string email, string refreshToken, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Live);
        await CredentialFiles.WriteAsync(Live, refreshToken, cancellationToken);
        await File.WriteAllTextAsync(StatePath, JsonSerializer.Serialize(new { oauthAccount = AppFactory.AccountJson(email) }), cancellationToken);
    }

    public PeerV2ImportHandler CreateHandler(TimeProvider clock, ClaudeStateFile stateFile)
    {
        string appData = Path.Combine(_root, "appdata");
        string profiles = Path.Combine(_root, "profiles");
        Directory.CreateDirectory(appData);
        Directory.CreateDirectory(profiles);
        SwitchOptions options = new(Live, StatePath, profiles, appData, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
        return new PeerV2ImportHandler(
            new EcdsaEcdhPeerCrypto(_laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [MachineId.Parse("desktop-01").Value] = _desktopKeys.PublicBundle }),
            new PeerV2ImportStorage(options, stateFile, _gate, _localPeers),
            ConfigurationDefaults.ForUser(_root, appData, Live),
            clock);
    }

    public void Dispose()
    {
        _localPeers.Dispose();
        _gate.Dispose();
        _laptopKeys.Dispose();
        _desktopKeys.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
