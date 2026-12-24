using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Sandbox;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Tests.Sandbox;

public sealed class SandboxScenarioAndSeedingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ccar-sandbox-seed-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void DefaultScenarioMatchesRichFleetComplexityAndRoundTripsJson()
    {
        DateTimeOffset now = new(2026, 9, 7, 12, 0, 0, TimeSpan.Zero);
        var scenario = SandboxScenario.CreateDefault(now);

        scenario.Accounts.Count.ShouldBeGreaterThanOrEqualTo(6);
        scenario.Accounts.Single(static a => a.Alias == "burn-one").UsageWindows.Single(static w => w.Kind == "weekly_all").Percent.ShouldBe(0);
        scenario.Accounts.Single(static a => a.Alias == "burn-two").UsageWindows.Single(static w => w.Kind == "weekly_all").Percent.ShouldBe(0);

        SandboxAccountScenario liveDesktop = scenario.Accounts.Single(static a => a.Alias == "live-desktop");
        liveDesktop.IsLive.ShouldBeTrue();
        liveDesktop.UsageWindows.Single(static w => w.Kind == "weekly_all").Percent.ShouldBe(23);
        liveDesktop.SecondaryHolders.ShouldNotBeNull();
        liveDesktop.SecondaryHolders.ShouldContain("wsl");

        SandboxAccountScenario ciHolder = scenario.Accounts.Single(static a => a.Alias == "ci-holder");
        ciHolder.UsageWindows.Single(static w => w.Kind == "weekly_all").Percent.ShouldBe(90);
        ciHolder.CiRoles.Count.ShouldBe(6);
        ciHolder.CiRoles.Count(static r => r.Keyed).ShouldBe(4);
        ciHolder.CiRoles.Count(static r => !r.Keyed).ShouldBe(2);

        scenario.Accounts.Single(static a => a.Alias == "shared-prof-a").BrowserProfileDirectory.ShouldBe("Profile 1");
        scenario.Accounts.Single(static a => a.Alias == "shared-prof-b").BrowserProfileDirectory.ShouldBe("Profile 1");
        scenario.Accounts.Single(static a => a.Alias == "near-limit").UsageWindows.Single(static w => w.Kind == "weekly_all").Percent.ShouldBe(96);

        scenario.OrgKillSwitches.Count.ShouldBe(6);
        scenario.RepoOverrides.Count.ShouldBe(2);
        scenario.LaneHistory.Count.ShouldBe(35);

        string json = scenario.ToJson().ToJsonString();
        Result<SandboxScenario, string> reparsed = SandboxScenario.Parse(json);
        reparsed.IsSuccess.ShouldBeTrue(reparsed.IsFailure ? reparsed.Error : string.Empty);
        reparsed.Value.Accounts.Count.ShouldBe(scenario.Accounts.Count);
        reparsed.Value.OrgKillSwitches.Count.ShouldBe(6);
        reparsed.Value.RepoOverrides.Count.ShouldBe(2);
        reparsed.Value.LaneHistory.Count.ShouldBe(35);
    }

    [Fact]
    public async Task SeedSandboxFilesPopulatesRosterUsageCacheLaneHistoryAndCredentialsStrictlyInsideSandbox()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DateTimeOffset now = new(2026, 9, 7, 12, 0, 0, TimeSpan.Zero);
        var scenario = SandboxScenario.CreateDefault(now);
        string sandboxDir = Path.Combine(_root, "sb-seed");
        ClaudeCodeAccountRotationConfiguration config = SandboxOptions.BuildConfiguration(sandboxDir, 0, scenario);

        await SandboxComposition.SeedSandboxFilesAsync(config, scenario, ct);

        using RosterFile rosterFile = new(config.AppDataDirectory);
        Roster roster = await rosterFile.ReadAsync(ct);
        roster.Entries.Count.ShouldBe(scenario.Accounts.Count);

        IReadOnlyList<LaneHistoryEntry> history = await rosterFile.History.ReadAsync(since: null, ct);
        history.Count.ShouldBe(35);

        SwitchOptions switchOptions = new(config.LiveConfigDirectory, config.StateFilePath, config.ProfilesRoot, config.AppDataDirectory, config.RefreshLockWaitBound, TimeSpan.Zero);
        using UsageSnapshotCache cache = new(switchOptions);
        IReadOnlyList<UsageSnapshot> snapshots = await cache.LoadAsync(ct);
        snapshots.Count.ShouldBe(scenario.Accounts.Count);

        ClaudeStateFile stateFile = new(config.StateFilePath);
        (await stateFile.ReadAccountBlockAsync(ct))!.Email!.Value.Value.ShouldBe("live-desktop@sandbox.test");

        string wslHolderPath = Path.Combine(config.ProfilesRoot, "live-desktop@sandbox.test", "sessions", "s2", HolderRecordFile.FileName);
        File.Exists(wslHolderPath).ShouldBeTrue();
        File.Exists(Path.Combine(config.LiveConfigDirectory, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();
        File.Exists(Path.Combine(config.AppDataDirectory, "sandbox-secrets.json")).ShouldBeTrue();
    }
}
