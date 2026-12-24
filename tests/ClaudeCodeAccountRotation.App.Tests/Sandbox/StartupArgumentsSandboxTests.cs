using System.Diagnostics;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Sandbox;
using ClaudeCodeAccountRotation.App.Tests.Switching;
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

    [Fact]
    public void StartupArgumentsParseConfigPortVersionHelpAndRejectUnknownOptions()
    {
        StartupArguments parsed = StartupArguments.Parse(["--config", "x.json", "--port", "5001"]).Value;
        parsed.ConfigPath.ShouldBe("x.json");
        parsed.Port.ShouldBe(5001);
        parsed.Open.ShouldBeFalse();

        StartupArguments.Parse(["--open"]).Value.Open.ShouldBeTrue();
        StartupArguments.Parse(["--read-ci-usage"]).Value.ReadCiUsage.ShouldBeTrue();
        parsed.ReadCiUsage.ShouldBeFalse();
        StartupArguments.Parse(["--read-ci-usage"]).Value.Emails.ShouldBeFalse();
        StartupArguments.Parse(["--read-ci-usage", "--emails"]).Value.Emails.ShouldBeTrue();
        StartupArguments.Parse(["--emails"]).Error.ShouldBe("--emails is valid only with --read-ci-usage");
        StartupArguments.Parse(["--read-ci-usage"]).Value.AllAccounts.ShouldBeFalse();
        StartupArguments.Parse(["--read-ci-usage", "--all-accounts"]).Value.AllAccounts.ShouldBeTrue();
        StartupArguments.Parse(["--all-accounts"]).Error.ShouldBe("--all-accounts is valid only with --read-ci-usage");
        StartupArguments.Parse(["--version"]).Value.ShowVersion.ShouldBeTrue();
        StartupArguments.Parse(["--help"]).Value.ShowHelp.ShouldBeTrue();
        StartupArguments.Parse(["-h"]).Value.ShowHelp.ShouldBeTrue();
        StartupArguments.Parse(["/?"]).Value.ShowHelp.ShouldBeTrue();
        StartupArguments.Parse(["--port", "0"]).Value.Port.ShouldBe(0);
        StartupArguments.Parse(["--port", "abc"]).IsFailure.ShouldBeTrue();
        StartupArguments.Parse(["--port", "-1"]).IsFailure.ShouldBeTrue();
        StartupArguments.Parse(["--bogus"]).IsFailure.ShouldBeTrue();
        StartupArguments.Parse(["unknowncmd"]).IsFailure.ShouldBeTrue();
        StartupArguments.Parse(["--config"]).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void HostConfigArgumentsSupportEqualsAndSpaceSeparatedFormsAndRejectMissingValues()
    {
        Result<StartupArguments, string> equalsForms = StartupArguments.Parse([
            "--ClaudeCodeAccountRotation:Key=Val",
            "--Logging:LogLevel:Default=Debug",
            "--port", "5010",
        ]);
        equalsForms.IsSuccess.ShouldBeTrue(equalsForms.IsFailure ? equalsForms.Error : string.Empty);
        equalsForms.Value.Port.ShouldBe(5010);

        Result<StartupArguments, string> spaceForms = StartupArguments.Parse([
            "--ClaudeCodeAccountRotation:Key", "Val",
            "--Logging:LogLevel:Default", "Debug",
            "--claudecodeaccountrotation:other", "123",
            "--logging:loglevel:microsoft", "Warning",
            "--port", "5011",
        ]);
        spaceForms.IsSuccess.ShouldBeTrue(spaceForms.IsFailure ? spaceForms.Error : string.Empty);
        spaceForms.Value.Port.ShouldBe(5011);

        Result<StartupArguments, string> missingAppConfigValue = StartupArguments.Parse(["--ClaudeCodeAccountRotation:Key"]);
        missingAppConfigValue.IsFailure.ShouldBeTrue();
        missingAppConfigValue.Error.ShouldContain("missing value");

        Result<StartupArguments, string> missingLoggingValue = StartupArguments.Parse(["--Logging:LogLevel:Default"]);
        missingLoggingValue.IsFailure.ShouldBeTrue();
        missingLoggingValue.Error.ShouldContain("missing value");

        Result<StartupArguments, string> missingUrlsValue = StartupArguments.Parse(["--urls"]);
        missingUrlsValue.IsFailure.ShouldBeTrue();
        missingUrlsValue.Error.ShouldContain("missing value");
    }

    [Fact]
    public async Task HelpListsEveryFlagAndDoesNotStartTheServer()
    {
        using Process process = new();
        process.StartInfo = new ProcessStartInfo(FollowerProcess.ExecutablePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        process.StartInfo.ArgumentList.Add("--help");
        process.Start().ShouldBeTrue();

        Task<string> stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, TestContext.Current.CancellationToken);
        bool exited = true;
        try
        {
            await process.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!process.HasExited)
        {
            exited = false;
            process.Kill(entireProcessTree: true);
        }

        exited.ShouldBeTrue("`--help` kept running, so the server started");
        process.ExitCode.ShouldBe(0);
        string output = await stdout;
        output.ShouldContain("--config");
        output.ShouldContain("--port");
        output.ShouldContain("--version");
        output.ShouldContain("--read-ci-usage");
        output.ShouldContain("--emails");
        output.ShouldContain("--help");
        output.ShouldContain("-h");
        output.ShouldContain("/?");
        output.ShouldContain("0 lets the operating system choose a free port");
        output.ShouldNotContain("Dashboard:");
        (await stderr).ShouldBeEmpty();
    }
}
