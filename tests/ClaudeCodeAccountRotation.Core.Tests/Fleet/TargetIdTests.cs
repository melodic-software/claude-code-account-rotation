using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.Core.Tests.Fleet;

public sealed class TargetIdTests
{
    [Fact]
    public void CanonicalSlugFormatsMachineSlashSide()
    {
        TargetId target = new(MachineId.Parse("workstation-1").Value, SideName.Wsl);

        target.Slug.ShouldBe("workstation-1/wsl");
        target.ToString().ShouldBe("workstation-1/wsl");
    }

    [Fact]
    public void ParseReadsCanonicalMachineSlashSide()
    {
        Result<TargetId, string> result = TargetId.Parse("workstation-1/wsl");

        result.IsSuccess.ShouldBeTrue();
        result.Value.Machine.ShouldBe(MachineId.Parse("workstation-1").Value);
        result.Value.Side.ShouldBe(SideName.Wsl);
    }

    [Theory]
    [InlineData("windows")]
    [InlineData("wsl")]
    [InlineData("linux_box")]
    public void ParseReadsBareSideSlugUnderLocalMachineForBackwardCompatibility(string bareSide)
    {
        Result<TargetId, string> result = TargetId.Parse(bareSide);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Machine.ShouldBe(MachineId.Local);
        result.Value.Side.ShouldBe(new SideName(bareSide));
        result.Value.Slug.ShouldBe("local/" + bareSide);
    }

    [Fact]
    public void ParseWithExplicitDefaultMachineUsesProvidedMachineForBareSide()
    {
        MachineId machine = MachineId.Parse("node-2").Value;

        Result<TargetId, string> result = TargetId.Parse("wsl", machine);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Machine.ShouldBe(machine);
        result.Value.Side.ShouldBe(SideName.Wsl);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a/b/c")]
    [InlineData("/wsl")]
    [InlineData("local/")]
    [InlineData("../wsl")]
    [InlineData("local/..")]
    [InlineData("Local/wsl")]
    [InlineData("local/WSL")]
    [InlineData("local\\wsl")]
    public void ParseRefusesMalformedTargets(string value)
    {
        TargetId.Parse(value).IsFailure.ShouldBeTrue();
    }
}
