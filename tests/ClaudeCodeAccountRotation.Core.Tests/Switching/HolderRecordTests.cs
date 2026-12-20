using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.Core.Tests.Switching;

public sealed class HolderRecordTests
{
    private static readonly DateTimeOffset _since = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);
    private static readonly RefreshTokenFingerprint _fingerprint = RefreshTokenFingerprint.FromRefreshToken("refresh-token");

    [Fact]
    public void AbsentMachineDefaultsToLocalMachineWhenResolvingTarget()
    {
        HolderRecord legacy = new(SideName.Wsl, _fingerprint, _since);
        MachineId local = MachineId.Parse("laptop-1").Value;

        legacy.Machine.ShouldBeNull();
        legacy.Target(local).ShouldBe(new TargetId(local, SideName.Wsl));
    }

    [Fact]
    public void ExplicitMachineIsPreservedWhenResolvingTarget()
    {
        MachineId remote = MachineId.Parse("desktop-2").Value;
        MachineId local = MachineId.Parse("laptop-1").Value;
        HolderRecord record = new(SideName.Windows, _fingerprint, _since, remote);

        record.Machine.ShouldBe(remote);
        record.Target(local).ShouldBe(new TargetId(remote, SideName.Windows));
    }

    [Fact]
    public void AbsentSessionFamilyDefaultsToDefaultAndExplicitSessionFamilyIsPreserved()
    {
        HolderRecord legacy = new(SideName.Wsl, _fingerprint, _since);
        SessionFamilyId secondary = SessionFamilyId.Parse("s2").Value;
        HolderRecord explicitFamily = new(SideName.Windows, _fingerprint, _since, SessionFamily: secondary);

        legacy.SessionFamily.ShouldBeNull();
        legacy.EffectiveSessionFamily.ShouldBe(SessionFamilyId.Default);
        explicitFamily.SessionFamily.ShouldBe(secondary);
        explicitFamily.EffectiveSessionFamily.ShouldBe(secondary);
    }
}
