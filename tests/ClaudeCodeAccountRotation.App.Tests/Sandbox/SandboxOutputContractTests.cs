using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Sandbox;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Tests.Sandbox;

public sealed class SandboxOutputContractTests : IDisposable
{
    private const string UsageLimitText = "sandbox injected HTTP 429 rate limit";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ccar-sandbox-output-tests", Guid.NewGuid().ToString("N"));
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 9, 7, 12, 0, 0, TimeSpan.Zero));
    private readonly SandboxRuntime _runtime;

    public SandboxOutputContractTests()
    {
        string sandboxDir = Path.Combine(_root, "sb");
        SandboxScenario scenario = SandboxScenario.Parse("""
            {
              "generatedAt": "2026-09-07T14:00:00+02:00",
              "accounts": [{
                "email": "one@sandbox.test",
                "isLive": true,
                "usageWindows": [
                  { "kind": "session", "percent": 95.5, "resetsAt": "2026-09-07T16:30:00+02:00" },
                  { "kind": "weekly_scoped", "percent": 71, "severity": "custom", "scopeDisplayName": "Opus", "isActive": false },
                  { "kind": "later_kind", "percent": 3 }
                ]
              }]
            }
            """).Value;
        ClaudeCodeAccountRotationConfiguration config = SandboxOptions.BuildConfiguration(sandboxDir, 0, scenario);
        _runtime = new SandboxRuntime(new SandboxOptions(sandboxDir, SandboxProviderKind.Fake, null, 0), config, scenario, _clock);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task SeededUsageCacheEntryKeepsItsExactJson()
    {
        await SandboxComposition.SeedSandboxFilesAsync(_runtime.Configuration, _runtime.Scenario, Token);

        string text = await File.ReadAllTextAsync(
            Path.Combine(_runtime.Configuration.AppDataDirectory, "state", UsageSnapshotCache.FileName),
            Token);

        string expected = """
            {"one@sandbox.test":{"capturedAt":"2026-09-07T12:00:00.0000000Z","source":"Cached","limits":[
            {"rawKind":"session","kind":"Session","group":"session","percent":95.5,"severity":"critical","resetsAt":"2026-09-07T14:30:00.0000000Z","scopeDisplayName":null,"isActive":true,"capturedAt":"2026-09-07T12:00:00.0000000Z"},
            {"rawKind":"weekly_scoped","kind":"WeeklyScoped","group":"weekly","percent":71,"severity":"custom","resetsAt":null,"scopeDisplayName":"Opus","isActive":false,"capturedAt":"2026-09-07T12:00:00.0000000Z"},
            {"rawKind":"later_kind","kind":"Unknown","group":"weekly","percent":3,"severity":"ok","resetsAt":null,"scopeDisplayName":null,"isActive":true,"capturedAt":"2026-09-07T12:00:00.0000000Z"}],
            "extraUsage":{"isEnabled":false,"disabledReason":"not_enabled","spendLimitReached":false}}}
            """.ReplaceLineEndings(string.Empty);
        JsonNode.Parse(text)!.ToJsonString().ShouldBe(expected);
    }

    [Fact]
    public async Task LoginSessionsKeepTheirMessagesAndSideEffectDetails()
    {
        AccountEmail email = AccountEmail.Parse("one@sandbox.test").Value;
        SandboxLoginSessionRunner runner = new(_runtime);

        LoginSession started = (await runner.StartAsync(email, _root, Token)).Value;
        started.State.ShouldBe(LoginSessionState.Pending);
        started.Message.ShouldBe("Sandbox login session ready.");
        started.ExpiresAt.ShouldBe(_clock.GetUtcNow().AddMinutes(10));
        started.SignInUrl!.OriginalString.ShouldBe("https://claude.ai/oauth/authorize?sandbox=1&login_hint=one%40sandbox.test");
        LoginSession completed = (await runner.SubmitCodeAsync(started.Id, "code", Token)).Value;
        completed.ShouldBe(started with { State = LoginSessionState.Completed, Message = "Sandbox login completed." });
        runner.Status(started.Id).ShouldBe(completed);
        (await runner.SubmitCodeAsync(LoginSessionId.New(), "code", Token)).Error.ShouldBe("no sandbox login session with that id");

        LoginSession family = (await runner.StartSessionFamilyAsync(email, familyId: null, Token)).Value;
        family.Message.ShouldBe("Sandbox session-family login ready.");
        family.SignInUrl!.OriginalString.ShouldBe("https://claude.ai/oauth/authorize?sandbox=1&family=s2");
        family.SessionFamily.ShouldBe(SessionFamilyId.Parse("s2").Value);
        runner.Status(family.Id).ShouldBe(family);

        string id = started.Id.Value;
        Recorded().ShouldBe(
        [
            $$"""claude.login.start|one@sandbox.test|{"email":"one@sandbox.test","sessionId":"{{id}}"}""",
            $$"""claude.login.complete|one@sandbox.test|{"email":"one@sandbox.test","sessionId":"{{id}}"}""",
            $$"""claude.login.session-family.start|one@sandbox.test|{"email":"one@sandbox.test","family":"s2","sessionId":"{{family.Id.Value}}"}""",
        ]);
    }

    [Fact]
    public async Task CiTokenSessionsKeepTheirMessagesAndSideEffectDetails()
    {
        AccountEmail email = AccountEmail.Parse("one@sandbox.test").Value;
        SandboxCiTokenSessionRunner runner = new(_runtime);

        LoginSession started = (await runner.StartAsync(new CiTokenRequest(email, []), Token)).Value;
        started.Message.ShouldBe("Sandbox CI token session ready.");
        started.SignInUrl!.OriginalString.ShouldBe("https://claude.ai/oauth/authorize?sandbox=1&setup_token=1&login_hint=one%40sandbox.test");
        LoginSession completed = (await runner.SubmitCodeAsync(started.Id, "code", Token)).Value;
        completed.ShouldBe(started with { State = LoginSessionState.Completed, Message = "Sandbox CI token generated and recorded." });
        runner.Status(started.Id).ShouldBe(completed);
        (await runner.SubmitCodeAsync(LoginSessionId.New(), "code", Token)).Error.ShouldBe("no sandbox CI token session with that id");

        string id = started.Id.Value;
        Recorded().ShouldBe(
        [
            $$"""claude.setup-token.start|one@sandbox.test|{"email":"one@sandbox.test","roleCount":"0","sessionId":"{{id}}"}""",
            $$"""claude.setup-token.complete|one@sandbox.test|{"email":"one@sandbox.test","sessionId":"{{id}}"}""",
        ]);
    }

    [Fact]
    public async Task InjectedRateLimitsKeepTheirTextStatusAndRetry()
    {
        _runtime.SetFaults(new SandboxFaultState(UsageRateLimited: true, GhRateLimited: true));
        UsageReadFailure usageFailure = new(UsageReadFailureKind.RateLimited, UsageLimitText, TimeSpan.FromSeconds(60));
        GhApiFailure ghFailure = new(GhApiReader.RateLimitMessage, RateLimited: true, Status: 429);
        SandboxLiveUsageReader live = new(_runtime, new ClaudeStateFile(_runtime.Configuration.StateFilePath));

        (await live.ReadAsync(Token)).Error.ShouldBe(UsageLimitText);
        (await new SandboxUsageEndpointClient(_runtime).ReadUsageAsync("token", Token)).Error.ShouldBe(usageFailure);
        (await new SandboxTokenRefreshClient(_runtime).RefreshAsync("token", Token)).Error.ShouldBe(usageFailure);
        (await new SandboxGhApiReader(_runtime).GetAsync("orgs/o/actions/secrets", Token)).Error.ShouldBe(ghFailure);
        (await new SandboxGhActionsRerunClient(_runtime).RerunFailedJobsAsync("o/r", 1, Token)).Error.ShouldBe(ghFailure);
        (await new SandboxGhVariableWriter(_runtime).SetOrganizationVariableAsync("o", "N", "v", new VariableVisibility("all", []), Token)).Error.ShouldBe(ghFailure);

        _runtime.SetFaults(new SandboxFaultState(UsageRateLimited: true, UsageErrorDetail: "custom detail"));
        (await live.ReadAsync(Token)).Error.ShouldBe("custom detail");
        (await new SandboxTokenRefreshClient(_runtime).RefreshAsync("token", Token)).Error.Detail.ShouldBe("custom detail");
        JsonSerializer.Serialize(_runtime.Faults).ShouldBe(
            """{"UsageRateLimited":true,"GhRateLimited":false,"UsageErrorDetail":"custom detail"}""");
    }

    [Theory]
    [InlineData("artifacts", """{"artifacts":[]}""")]
    [InlineData("Runs", """{"workflow_runs":[]}""")]
    [InlineData("runs/7/jobs?per_page=50", """{"jobs":[]}""")]
    [InlineData("caches", "{}")]
    public async Task RepositoryActionsReadsAnswerEmptyLists(string tail, string expected)
    {
        Result<JsonNode, GhApiFailure> read = await new SandboxGhApiReader(_runtime).GetAsync("repos/o/r/actions/" + tail, Token);

        read.Value.ToJsonString().ShouldBe(expected);
    }

    private List<string> Recorded() =>
        [.. _runtime.GetSideEffects().Select(static effect => $"{effect.Kind}|{effect.Target}|{JsonSerializer.Serialize(effect.Details)}")];
}
