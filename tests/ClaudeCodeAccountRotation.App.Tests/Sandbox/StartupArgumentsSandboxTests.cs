using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Sandbox;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Tests.Sandbox;

public sealed class StartupArgumentsSandboxTests
{
    [Fact]
    public void SandboxFlagDefaultsProviderToFake()
    {
        Result<StartupArguments, string> parsed = StartupArguments.Parse(["--sandbox", "/tmp/my-sandbox"]);

        parsed.IsSuccess.ShouldBeTrue(parsed.IsFailure ? parsed.Error : string.Empty);
        parsed.Value.IsSandbox.ShouldBeTrue();
        parsed.Value.SandboxDirectory.ShouldBe("/tmp/my-sandbox");
        parsed.Value.Provider.ShouldBe(SandboxProvider.Fake);
        parsed.Value.EffectiveProvider.ShouldBe(SandboxProvider.Fake);
    }

    [Fact]
    public void SandboxAcceptsReplayProviderScenarioAndEphemeralPort()
    {
        Result<StartupArguments, string> parsed = StartupArguments.Parse([
            "--sandbox", "/tmp/my-sandbox",
            "--provider", "replay",
            "--scenario", "/tmp/scenario.json",
            "--port", "0",
        ]);

        parsed.IsSuccess.ShouldBeTrue(parsed.IsFailure ? parsed.Error : string.Empty);
        parsed.Value.IsSandbox.ShouldBeTrue();
        parsed.Value.Provider.ShouldBe(SandboxProvider.Replay);
        parsed.Value.EffectiveProvider.ShouldBe(SandboxProvider.Replay);
        parsed.Value.ScenarioPath.ShouldBe("/tmp/scenario.json");
        parsed.Value.Port.ShouldBe(0);
    }

    [Theory]
    [InlineData("fake")]
    [InlineData("replay")]
    [InlineData("FAKE")]
    [InlineData("Replay")]
    public void ProviderFakeOrReplayIsRefusedWithoutSandbox(string provider)
    {
        Result<StartupArguments, string> parsed = StartupArguments.Parse(["--provider", provider]);

        parsed.IsFailure.ShouldBeTrue();
        parsed.Error.ShouldContain("--sandbox");
    }

    [Fact]
    public void ScenarioFlagIsRefusedWithoutSandbox()
    {
        Result<StartupArguments, string> parsed = StartupArguments.Parse(["--scenario", "demo.json"]);

        parsed.IsFailure.ShouldBeTrue();
        parsed.Error.ShouldContain("--sandbox");
    }

    [Theory]
    [InlineData("live")]
    [InlineData("invalid")]
    public void UnknownOrUnsupportedProviderIsRefused(string provider)
    {
        Result<StartupArguments, string> parsed = StartupArguments.Parse(["--sandbox", "/tmp/sb", "--provider", provider]);

        parsed.IsFailure.ShouldBeTrue();
        parsed.Error.ShouldContain("--provider");
    }

    [Fact]
    public void SandboxWithoutDirectoryArgumentIsRefused()
    {
        Result<StartupArguments, string> parsed = StartupArguments.Parse(["--sandbox"]);

        parsed.IsFailure.ShouldBeTrue();
        parsed.Error.ShouldContain("--sandbox");
    }

    [Fact]
    public void PortOutOfRangeOrMissingIsRefused()
    {
        StartupArguments.Parse(["--port", "65536"]).IsFailure.ShouldBeTrue();
        StartupArguments.Parse(["--port"]).IsFailure.ShouldBeTrue();
        StartupArguments.Parse(["--port", "65535"]).Value.Port.ShouldBe(65535);
    }

    [Fact]
    public void SnapshotRedactedSubcommandIsParsedWithArguments()
    {
        Result<StartupArguments, string> parsed = StartupArguments.Parse(["snapshot-redacted", "--output", "out.json"]);

        parsed.IsSuccess.ShouldBeTrue(parsed.IsFailure ? parsed.Error : string.Empty);
        parsed.Value.Subcommand.ShouldBe("snapshot-redacted");
        parsed.Value.SubcommandArgs.ShouldBe(["--output", "out.json"]);
    }

    [Fact]
    public void RefreshSubcommandWithSandboxEntersSandboxModeCleanly()
    {
        Result<StartupArguments, string> parsed = StartupArguments.Parse([
            "refresh",
            "--sandbox", "/tmp/my-sandbox",
            "--wait",
            "--account", "burn-one@sandbox.test",
        ]);

        parsed.IsSuccess.ShouldBeTrue(parsed.IsFailure ? parsed.Error : string.Empty);
        parsed.Value.Subcommand.ShouldBe("refresh");
        parsed.Value.IsSandbox.ShouldBeTrue();
        parsed.Value.SandboxDirectory.ShouldBe("/tmp/my-sandbox");
        parsed.Value.Provider.ShouldBe(SandboxProvider.Fake);
        parsed.Value.SubcommandArgs.ShouldBe(["--wait", "--account", "burn-one@sandbox.test"]);
    }

    [Fact]
    public void McpSubcommandWithSandboxProviderAndPortEntersSandboxModeCleanly()
    {
        Result<StartupArguments, string> parsed = StartupArguments.Parse([
            "mcp",
            "--sandbox", "/tmp/my-sandbox",
            "--provider", "replay",
            "--scenario", "/tmp/scenario.json",
            "--port", "49123",
        ]);

        parsed.IsSuccess.ShouldBeTrue(parsed.IsFailure ? parsed.Error : string.Empty);
        parsed.Value.Subcommand.ShouldBe("mcp");
        parsed.Value.IsSandbox.ShouldBeTrue();
        parsed.Value.SandboxDirectory.ShouldBe("/tmp/my-sandbox");
        parsed.Value.Provider.ShouldBe(SandboxProvider.Replay);
        parsed.Value.ScenarioPath.ShouldBe("/tmp/scenario.json");
        parsed.Value.Port.ShouldBe(49123);
        parsed.Value.SubcommandArgs.ShouldBeNull();
    }
}
