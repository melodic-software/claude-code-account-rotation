using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.Core.Tests.Fleet;

public sealed class MachineConfigurationTests
{
    [Fact]
    public void DefaultConfigurationIsLocalStandaloneWithoutMeshListener()
    {
        MachineConfiguration configuration = MachineConfiguration.Default;

        configuration.Id.ShouldBe(MachineId.Local);
        configuration.Label.ShouldBe("local");
        configuration.Role.ShouldBe(MachineRole.Standalone);
        configuration.MeshListenAddress.ShouldBeNull();
    }

    [Fact]
    public void RecordPreservesPrimaryRoleAndOptionalMeshListenAddress()
    {
        MachineId id = MachineId.Parse("desktop-1").Value;
        MachineConfiguration primary = new(id, "Desktop", MachineRole.Primary, "100.64.0.10:48212");

        primary.Id.ShouldBe(id);
        primary.Label.ShouldBe("Desktop");
        primary.Role.ShouldBe(MachineRole.Primary);
        primary.MeshListenAddress.ShouldBe("100.64.0.10:48212");
    }

    [Fact]
    public void RootConfigurationDefaultsMachineAndRemotePeersToNull()
    {
        ClaudeCodeAccountRotationConfiguration config = new(
            LiveConfigDirectory: "/live",
            StateFilePath: "/state.json",
            ProfilesRoot: "/profiles",
            AppDataDirectory: "/appdata",
            StatuslineTeePath: "/tee.json",
            ListenPort: 48211,
            RefreshLockWaitBound: TimeSpan.FromSeconds(30),
            ClaudeExecutable: null,
            UserAgentProductToken: "claude-code-account-rotation",
            BrowserExecutables: new Dictionary<string, string>());

        config.Machine.ShouldBeNull();
        config.RemotePeers.ShouldBeNull();
    }
}
