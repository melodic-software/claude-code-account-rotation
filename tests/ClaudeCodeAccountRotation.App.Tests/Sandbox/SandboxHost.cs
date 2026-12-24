using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Sandbox;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using Microsoft.AspNetCore.Builder;

namespace ClaudeCodeAccountRotation.App.Tests.Sandbox;

internal static class SandboxHost
{
    public static async Task<Result<bool, string>> ComposeAsync(WebApplicationBuilder builder, string[] args, CancellationToken cancellationToken)
    {
        Result<StartupArguments, string> parsed = StartupArguments.Parse(args);
        parsed.IsSuccess.ShouldBeTrue();
        return await AppComposition.ComposeAsync(builder, parsed.Value, args, cancellationToken);
    }

    public static async Task<SandboxRuntime> InstallAsync(AppFactory factory, SandboxScenario scenario, CancellationToken cancellationToken)
    {
        ClaudeCodeAccountRotationConfiguration config = new(
            LiveConfigDirectory: factory.LiveDirectory,
            StateFilePath: factory.StateFilePath,
            ProfilesRoot: factory.ProfilesRoot,
            AppDataDirectory: factory.AppData,
            StatuslineTeePath: Path.Combine(factory.LiveDirectory, "rate-limits", "rate-limits.json"),
            ListenPort: 48211,
            RefreshLockWaitBound: TimeSpan.FromMilliseconds(300),
            ClaudeExecutable: null,
            UserAgentProductToken: "claude-code-account-rotation",
            BrowserExecutables: new Dictionary<string, string>(),
            SharedStore: true,
            LaneRepositories: scenario.LaneRepositories,
            LaneCatalog: new LaneCatalogSource(scenario.Organization + "/lane-catalog", "lane-funding.json", "main"));

        SandboxComposition.WriteSandboxMarker(factory.Root);
        await SandboxComposition.SeedSandboxFilesAsync(config, scenario, cancellationToken);

        SandboxRuntime runtime = new(
            new SandboxOptions(factory.Root, SandboxProviderKind.Fake, null, 0),
            config,
            scenario,
            factory.Clock);
        factory.Overrides = services => SandboxComposition.ApplySandboxServices(services, runtime);
        return runtime;
    }
}
