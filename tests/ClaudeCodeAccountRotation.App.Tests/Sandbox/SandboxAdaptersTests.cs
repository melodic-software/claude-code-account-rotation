using System.Text.Json;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Sandbox;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Tests.Sandbox;

public sealed class SandboxAdaptersTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ccar-sandbox-adapter-tests", Guid.NewGuid().ToString("N"));
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 9, 7, 12, 0, 0, TimeSpan.Zero));
    private readonly SandboxRuntime _runtime;

    public SandboxAdaptersTests()
    {
        string sandboxDir = Path.Combine(_root, "sb");
        var scenario = SandboxScenario.CreateDefault(_clock.GetUtcNow());
        ClaudeCodeAccountRotationConfiguration config = SandboxOptions.BuildConfiguration(sandboxDir, 0, scenario);
        SandboxOptions options = new(sandboxDir, SandboxProviderKind.Fake, null, 0);
        _runtime = new SandboxRuntime(options, config, scenario, _clock);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task SecretStoreStaysPurelyInMemoryAndRecordsRedactedSideEffects()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        AccountEmail email = AccountEmail.Parse("burn-one@sandbox.test").Value;
        SandboxSecretStore store = new(_runtime);

        (await store.ProbeAsync(ct)).IsSuccess.ShouldBeTrue();
        (await store.ReadAsync(SecretKind.CiToken, email, ct)).Value.ShouldNotBeNullOrWhiteSpace();
        (await store.WriteAsync(SecretKind.ConsoleApiKey, email, "sk-ant-api03-super-secret-value", ct)).IsSuccess.ShouldBeTrue();
        (await store.ReadAsync(SecretKind.ConsoleApiKey, email, ct)).Value.ShouldBe("sk-ant-api03-super-secret-value");
        (await store.DeleteAsync(SecretKind.ConsoleApiKey, email, ct)).IsSuccess.ShouldBeTrue();
        (await store.ReadAsync(SecretKind.ConsoleApiKey, email, ct)).Value.ShouldBeNull();

        File.Exists(_runtime.SecretsFilePath).ShouldBeFalse();
        IReadOnlyList<SandboxSideEffect> effects = _runtime.GetSideEffects();
        effects.ShouldContain(static e => e.Kind == "secret.write");
        effects.ShouldContain(static e => e.Kind == "secret.delete");
        effects.ShouldNotContain(static e => e.Details.Values.Any(v => v != null && v.Contains("super-secret", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task GitHubAdaptersServeCatalogSecretsVariablesAndRecordWritesWithoutRunningGh()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        SandboxGhApiReader reader = new(_runtime);
        SandboxCiSecretWriter secretWriter = new(_runtime);
        SandboxGhVariableWriter variableWriter = new(_runtime);
        SandboxGhActionsRerunClient rerunClient = new(_runtime);

        Result<LaneCatalog, GhApiFailure> catalog = await reader.ReadLaneCatalogAsync(_runtime.Configuration.LaneCatalog!, ct);
        catalog.IsSuccess.ShouldBeTrue(catalog.IsFailure ? catalog.Error.Message : string.Empty);
        catalog.Value.Roles.Count.ShouldBe(6);

        Result<OrganizationSecrets, GhApiFailure> orgSecrets = await reader.ListOrganizationSecretsAsync(SandboxScenario.DefaultOrganization, ct);
        orgSecrets.IsSuccess.ShouldBeTrue();
        orgSecrets.Value.Secrets.Count.ShouldBe(10);

        CiTokenSecret tokenSecret = new("REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", CiSecretScope.Organization, SandboxScenario.DefaultOrganization);
        (await secretWriter.CheckAsync(ct)).IsSuccess.ShouldBeTrue();
        (await secretWriter.SetAsync(tokenSecret, OrgSecretVisibility.All, [], "sk-ant-oat01-sandbox-token", ct)).IsSuccess.ShouldBeTrue();

        CiTokenSecret repoSecret = new("CLAUDE_CODE_OAUTH_TOKEN", CiSecretScope.Repository, "sandbox-org/app-service");
        (await secretWriter.SetAsync(repoSecret, null, [], "value", ct)).IsFailure.ShouldBeTrue();

        Result<Unit, GhApiFailure> varSet = await variableWriter.SetOrganizationVariableAsync(
            SandboxScenario.DefaultOrganization,
            "AUTOMATION_LANES_ENABLED",
            "false",
            new VariableVisibility("all", []),
            ct);
        varSet.IsSuccess.ShouldBeTrue();
        (await reader.GetVariableAsync(GitHubScopeTarget.Organization(SandboxScenario.DefaultOrganization), "AUTOMATION_LANES_ENABLED", ct)).Value.ShouldBe("false");

        Result<Unit, GhApiFailure> missingVar = await variableWriter.SetOrganizationVariableAsync(
            SandboxScenario.DefaultOrganization,
            "NON_EXISTENT_SWITCH",
            "true",
            new VariableVisibility("all", []),
            ct);
        missingVar.IsFailure.ShouldBeTrue();
        missingVar.Error.Status.ShouldBe(404);

        (await rerunClient.RerunFailedJobsAsync("sandbox-org/app-service", 42, ct)).IsSuccess.ShouldBeTrue();

        _runtime.GetSideEffects("gh.secret.set").Count.ShouldBe(1);
        _runtime.GetSideEffects("gh.variable.set").Count.ShouldBe(1);
        _runtime.GetSideEffects("gh.actions.rerun").Count.ShouldBe(1);

        _runtime.SetFaults(new SandboxFaultState(GhRateLimited: true));
        (await reader.ListOrganizationSecretsAsync(SandboxScenario.DefaultOrganization, ct)).Error.RateLimited.ShouldBeTrue();
        (await rerunClient.RerunFailedJobsAsync("sandbox-org/app-service", 43, ct)).Error.RateLimited.ShouldBeTrue();
    }

    [Fact]
    public async Task ClaudeUsageRefreshBrowserAndRemoteControlAdaptersAreDeterministicAndRecordSideEffects()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await SandboxComposition.SeedSandboxFilesAsync(_runtime.Configuration, _runtime.Scenario, ct);
        ClaudeStateFile stateFile = new(_runtime.Configuration.StateFilePath);

        SandboxClaudeCli cli = new(_runtime, stateFile);
        Result<ClaudeAuthStatus, string> status = await cli.ReadAsync(_runtime.Configuration.LiveConfigDirectory, ct);
        status.IsSuccess.ShouldBeTrue();
        status.Value.LoggedIn.ShouldBeTrue();
        status.Value.Email.ShouldBe("live-desktop@sandbox.test");

        (await cli.LogoutAsync(_runtime.Configuration.LiveConfigDirectory, ct)).IsSuccess.ShouldBeTrue();
        (await cli.ReadAsync(_runtime.Configuration.LiveConfigDirectory, ct)).Value.LoggedIn.ShouldBeFalse();

        SandboxUsageEndpointClient usageClient = new(_runtime);
        Result<JsonDocument, UsageReadFailure> usageRead = await usageClient.ReadUsageAsync(SandboxRuntime.InitialAccessToken("ci-holder@sandbox.test"), ct);
        usageRead.IsSuccess.ShouldBeTrue();
        using (usageRead.Value)
        {
            Result<IReadOnlyList<UsageLimit>, string> parsed = UsageResponseParser.ParseLimits(usageRead.Value.RootElement);
            parsed.IsSuccess.ShouldBeTrue();
            parsed.Value.Single(static l => l.Kind == LimitKind.WeeklyAll).Percent.ShouldBe(90);
        }

        SandboxTokenRefreshClient refreshClient = new(_runtime);
        Result<RefreshedTokens, UsageReadFailure> refreshed = await refreshClient.RefreshAsync(SandboxRuntime.InitialRefreshToken("burn-one@sandbox.test"), ct);
        refreshed.IsSuccess.ShouldBeTrue();
        (await usageClient.ReadUsageAsync(refreshed.Value.AccessToken, ct)).IsSuccess.ShouldBeTrue();

        _runtime.SetFaults(new SandboxFaultState(UsageRateLimited: true));
        (await usageClient.ReadUsageAsync(refreshed.Value.AccessToken, ct)).Error.Kind.ShouldBe(UsageReadFailureKind.RateLimited);
        _runtime.SetFaults(new SandboxFaultState());

        SandboxLiveUsageReader liveUsage = new(_runtime, stateFile);
        (await liveUsage.ReadAsync(ct)).IsSuccess.ShouldBeTrue();

        SandboxBrowserLauncher browser = new(_runtime);
        browser.Launch(BrowserFamily.Chrome, "Profile 1", new Uri("https://claude.ai/oauth/authorize?state=abc")).IsSuccess.ShouldBeTrue();

        SandboxBrowserProfileReader profiles = new(_runtime);
        (await profiles.ReadAsync(ct)).ShouldContain(static p => p.Directory == "Profile 1");

        SandboxRemoteControlTask rc = new(_runtime);
        (await rc.IsRunningAsync(ct)).Value.ShouldBeTrue();
        (await rc.RestartAsync(startIfStopped: true, ct)).IsSuccess.ShouldBeTrue();

        SandboxDesktopNotifier notifier = new(_runtime);
        (await notifier.ShowAsync("Quota alert", "ci-holder reached 90%", ct)).IsSuccess.ShouldBeTrue();

        _runtime.GetSideEffects("claude.logout").Count.ShouldBe(1);
        _runtime.GetSideEffects("token.refresh").Count.ShouldBe(1);
        _runtime.GetSideEffects("browser.launch").Count.ShouldBe(1);
        _runtime.GetSideEffects("remote-control.restart").Count.ShouldBe(1);
        _runtime.GetSideEffects("desktop.notify").Count.ShouldBe(1);
    }
}
