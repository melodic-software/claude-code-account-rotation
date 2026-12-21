using System.Text.Json;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;

namespace ClaudeCodeAccountRotation.App.Tests.Dashboard;

public sealed class DashboardContractPolishTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DashboardSidesAndFleetConfigShareSingleResolvedDefaultMachineLabel()
    {
        await using AppFactory factory = new();
        using HttpClient client = factory.CreateClient();
        string expectedLabel = FleetRuntimeConfig.ResolveDisplayLabel(null);

        using JsonDocument doc = await GetJsonAsync(client, "/api/dashboard");
        JsonElement root = doc.RootElement;

        root.GetProperty("machineLabel").GetString().ShouldBe(expectedLabel);
        root.GetProperty("version").GetString().ShouldBe(AppComposition.Version);

        using JsonDocument fleetConfig = await GetJsonAsync(client, "/api/fleet/config");
        fleetConfig.RootElement.GetProperty("machineLabel").GetString().ShouldBe(expectedLabel);
        fleetConfig.RootElement.GetProperty("pairingBundle").GetProperty("label").GetString().ShouldBe(expectedLabel);
    }

    [Fact]
    public async Task DashboardAndSidesEmitConfiguredMachineLabelAndPeerVersion()
    {
        await using AppFactory factory = new(sharedStore: true);
        factory.ConfigureMachine(MachineId.Parse("workstation-1").Value, "Workstation", MachineRole.Primary);
        FakePeer peer = new(new PeerDashboard(
            SideName.Wsl,
            LiveAccount: null,
            LiveFingerprint: null,
            ImportJournalStep: null,
            Version: "3.7.9"));
        factory.Overrides = services =>
        {
            services.AddSingleton(new PeerRegistry([new Peer(peer, Host: null, StorePathFromPeer: "/mnt/store")]));
        };
        using HttpClient client = factory.CreateClient();

        using JsonDocument dash = await GetJsonAsync(client, "/api/dashboard");
        dash.RootElement.GetProperty("machineLabel").GetString().ShouldBe("Workstation");
        dash.RootElement.GetProperty("version").GetString().ShouldBe(AppComposition.Version);

        using JsonDocument sides = await GetJsonAsync(client, "/api/sides");
        JsonElement wsl = sides.RootElement.EnumerateArray().Single();
        wsl.GetProperty("machineLabel").GetString().ShouldBe("Workstation");
        wsl.GetProperty("version").GetString().ShouldBe("3.7.9");
    }

    [Fact]
    public async Task RefreshPassSummaryReportsAllUpToDateWhenEveryBudgetSkipIsFreshCooldown()
    {
        await using AppFactory factory = new();
        RosterFile roster = factory.Services.GetRequiredService<RosterFile>();
        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        AccountEmail first = AccountEmail.Parse("alpha@example.com").Value;
        AccountEmail second = AccountEmail.Parse("beta@example.com").Value;
        _ = await roster.UpdateAsync(_ => new Roster([new RosterEntry(first), new RosterEntry(second)]), Token);

        DateTimeOffset now = factory.Clock.GetUtcNow();
        quota.RecordOutcome(first, new RefreshOutcome(RefreshOutcomeKind.BudgetRefused, RefreshMessages.ReadRecently(TimeSpan.FromSeconds(45)), now.AddMinutes(4), now));
        quota.RecordOutcome(second, new RefreshOutcome(RefreshOutcomeKind.BudgetRefused, RefreshMessages.ReadRecently(TimeSpan.FromSeconds(120)), now.AddMinutes(3), now));
        quota.RecordPassSummary(new Dictionary<RefreshOutcomeKind, int> { [RefreshOutcomeKind.BudgetRefused] = 2 });

        using HttpClient client = factory.CreateClient();
        using JsonDocument doc = await GetJsonAsync(client, "/api/dashboard");

        doc.RootElement.GetProperty("refresh").GetProperty("summary").GetString()
            .ShouldBe("all up to date");
    }

    [Fact]
    public async Task RefreshPassSummaryKeepsSpentBudgetErrorsSeparateFromCooldownSkips()
    {
        await using AppFactory factory = new();
        RosterFile roster = factory.Services.GetRequiredService<RosterFile>();
        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        AccountEmail fresh = AccountEmail.Parse("fresh@example.com").Value;
        AccountEmail spent = AccountEmail.Parse("spent@example.com").Value;
        _ = await roster.UpdateAsync(_ => new Roster([new RosterEntry(fresh), new RosterEntry(spent)]), Token);

        DateTimeOffset now = factory.Clock.GetUtcNow();
        quota.RecordOutcome(fresh, new RefreshOutcome(RefreshOutcomeKind.BudgetRefused, RefreshMessages.ReadRecently(TimeSpan.FromSeconds(30)), now.AddMinutes(4), now));
        quota.RecordOutcome(spent, new RefreshOutcome(RefreshOutcomeKind.BudgetRefused, RefreshMessages.BudgetSpent, now.AddMinutes(10), now));
        quota.RecordPassSummary(new Dictionary<RefreshOutcomeKind, int> { [RefreshOutcomeKind.BudgetRefused] = 2 });

        using HttpClient client = factory.CreateClient();
        using JsonDocument doc = await GetJsonAsync(client, "/api/dashboard");

        doc.RootElement.GetProperty("refresh").GetProperty("summary").GetString()
            .ShouldBe("last pass: 1 budget refused, 1 up to date");
    }

    private static async Task<JsonDocument> GetJsonAsync(HttpClient client, string path)
    {
        using HttpResponseMessage response = await client.GetAsync(new Uri(path, UriKind.Relative), Token);
        response.IsSuccessStatusCode.ShouldBeTrue();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Token));
    }

    private sealed class FakePeer(PeerDashboard dashboard) : IPeerRotationInstance
    {
        public SideName Side => dashboard.Side;

        public Task<Core.Result<PeerDashboard, string>> ReadDashboardAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Core.Result<PeerDashboard, string>.Success(dashboard));

        public Task<Core.Result<ImportAnswer, string>> ImportAsync(ImportRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Core.Result<ImportResult, string>> CommitImportAsync(AccountEmail email, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Core.Result<Core.Unit, string>> AbortImportAsync(AccountEmail email, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Core.Result<ImportStatus, string>> ImportStatusAsync(AccountEmail email, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Core.Result<string, string>> ShutdownAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Core.Result<LogOutAnswer, string>> LogOutAsync(AccountEmail email, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Core.Result<PeerUsageRead, string>> ReadUsageAsync(AccountEmail email, RefreshTokenFingerprint? expected, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
