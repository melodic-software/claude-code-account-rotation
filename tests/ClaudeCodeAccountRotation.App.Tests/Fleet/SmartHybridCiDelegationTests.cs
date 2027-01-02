using System.Net;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

public sealed class SmartHybridCiDelegationTests
{
    private const string AlphaEmail = "alpha@example.com";
    private const string OrgName = "acme-org";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SingleAssignDelegatesToOnlinePeerHoldingSecretAndSyncsRosterBackImmediately()
    {
        var desktopStore = new InMemorySecretStore();
        var laptopStore = new InMemorySecretStore();
        var desktopGh = new StubGhApiReader();
        desktopGh.SetSecretAccess(OrgName, "MAIN_CLAUDE_CODE_OAUTH_TOKEN");

        await using var mesh = InProcessPeerMesh.Create(
            desktop: new MeshSide(Overrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(desktopStore));
                services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(desktopGh));
            }),
            laptop: new MeshSide(Overrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(laptopStore));
                services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(new UnavailableGhApiReader("gh not installed")));
            }));

        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        string fakeToken = SetupTokenScript.FakeToken('D', 60);
        await SeedDesktopCiTokenAsync(mesh, desktopStore, fakeToken);

        using HttpClient laptopClient = mesh.Laptop.CreateMutatingClient();
        HttpResponseMessage response = await laptopClient.PostAsJsonAsync(
            "/api/accounts/" + Uri.EscapeDataString(AlphaEmail) + "/assign",
            new
            {
                role = new { prefix = "MAIN", organization = OrgName },
                halves = "token",
            },
            Token);

        string body = await response.Content.ReadAsStringAsync(Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        body.ShouldNotContain(fakeToken);

        mesh.Desktop.Secrets.Sets.Count.ShouldBe(1);
        mesh.Laptop.Secrets.Sets.ShouldBeEmpty();

        RosterEntry? laptopAlpha = (await mesh.Laptop.Services.GetRequiredService<RosterFile>().ReadAsync(Token)).Find(alpha);
        laptopAlpha.ShouldNotBeNull();
        laptopAlpha.CiRoles.ShouldContain(static r => r.Role.Prefix == "MAIN" && r.HasToken);
        IReadOnlyList<LaneHistoryEntry> laptopHistory = await mesh.Laptop.Services.GetRequiredService<RosterFile>().History.ReadAsync(null, Token);
        laptopHistory.ShouldContain(static h => h.Account == AlphaEmail && h.Role.Prefix == "MAIN");
    }

    [Theory]
    [InlineData("/api/accounts/alpha@example.com/assign", """{ "role": { "prefix": "MAIN", "organization": "acme-org" }, "halves": "token" }""")]
    [InlineData("/api/assign", """{ "rows": [ { "account": "alpha@example.com", "role": { "prefix": "MAIN", "organization": "acme-org" }, "halves": "token" } ] }""")]
    public async Task ARosterThatCannotBeReadInFullIsNotTakenForAMissingSecretAndNoPeerIsAsked(string route, string body)
    {
        var desktopStore = new InMemorySecretStore();
        var laptopStore = new InMemorySecretStore();
        var gh = new StubGhApiReader();
        gh.SetSecretAccess(OrgName, "MAIN_CLAUDE_CODE_OAUTH_TOKEN");
        await using var mesh = InProcessPeerMesh.Create(
            desktop: new MeshSide(Overrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(desktopStore));
                services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(gh));
            }),
            laptop: new MeshSide(Overrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(laptopStore));
                services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(gh));
            }));
        await SeedDesktopCiTokenAsync(mesh, desktopStore, SetupTokenScript.FakeToken('D', 60));
        await laptopStore.WriteAsync(SecretKind.CiToken, AccountEmail.Parse(AlphaEmail).Value, SetupTokenScript.FakeToken('L', 60), Token);
        const string damaged = """{ "accounts": [ { "email": "alpha.example.com", "ciTokenStoredOn": "2026-09-07" } ] }""";
        string rosterPath = Path.Combine(mesh.Laptop.AppData, RosterFile.FileName);
        await File.WriteAllTextAsync(rosterPath, damaged, Token);

        using HttpClient laptopClient = mesh.Laptop.CreateMutatingClient();
        using StringContent content = new(body, System.Text.Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await laptopClient.PostAsync(new Uri(route, UriKind.Relative), content, Token);
        string answer = await response.Content.ReadAsStringAsync(Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, answer);
        JsonNode.Parse(answer)!["refusal"]!.GetValue<string>().ShouldBe("RosterUnreadable");
        mesh.Desktop.Secrets.Sets.ShouldBeEmpty();
        mesh.Laptop.Secrets.Sets.ShouldBeEmpty();
        (await File.ReadAllTextAsync(rosterPath, Token)).ShouldBe(damaged);
    }

    [Fact]
    public async Task BatchAssignDelegatesAndProxiesJobStatusPolling()
    {
        var desktopStore = new InMemorySecretStore();
        var laptopStore = new InMemorySecretStore();
        var desktopGh = new StubGhApiReader();
        desktopGh.SetSecretAccess(OrgName, "MAIN_CLAUDE_CODE_OAUTH_TOKEN");

        await using var mesh = InProcessPeerMesh.Create(
            desktop: new MeshSide(Overrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(desktopStore));
                services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(desktopGh));
            }),
            laptop: new MeshSide(Overrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(laptopStore));
                services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(new UnavailableGhApiReader("gh not installed")));
            }));

        await SeedDesktopCiTokenAsync(mesh, desktopStore, SetupTokenScript.FakeToken('B', 60));

        using HttpClient laptopClient = mesh.Laptop.CreateMutatingClient();
        HttpResponseMessage accepted = await laptopClient.PostAsJsonAsync(
            "/api/assign",
            new
            {
                rows = new[]
                {
                    new
                    {
                        account = AlphaEmail,
                        role = new { prefix = "MAIN", organization = OrgName },
                        halves = "token",
                    },
                },
            },
            Token);

        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        JsonObject? acceptedBody = await accepted.Content.ReadFromJsonAsync<JsonObject>(Token);
        string jobId = acceptedBody!["id"]!.GetValue<string>();
        accepted.Headers.Location!.ToString().ShouldBe("/api/assign/" + Uri.EscapeDataString(jobId));

        JsonObject? jobStatus = null;
        for (int attempt = 0; attempt < 30; attempt++)
        {
            HttpResponseMessage poll = await laptopClient.GetAsync(new Uri("/api/assign/" + Uri.EscapeDataString(jobId), UriKind.Relative), Token);
            poll.StatusCode.ShouldBe(HttpStatusCode.OK);
            jobStatus = await poll.Content.ReadFromJsonAsync<JsonObject>(Token);
            if (jobStatus!["done"]?.GetValue<bool>() == true)
            {
                break;
            }

            await Task.Delay(50, Token);
        }

        jobStatus.ShouldNotBeNull();
        jobStatus["done"]!.GetValue<bool>().ShouldBeTrue();
        mesh.Desktop.Secrets.Sets.Count.ShouldBe(1);
    }

    [Fact]
    public async Task RolesCheckAndKillSwitchesDelegateWhenLocalGhIsUnavailableAndRunLocallyWhenSecretsAreLocal()
    {
        var desktopStore = new InMemorySecretStore();
        var laptopStore = new InMemorySecretStore();
        var desktopGh = new StubGhApiReader();
        desktopGh.SetOrganizationSecrets(OrgName, "MAIN_CLAUDE_CODE_OAUTH_TOKEN");
        desktopGh.SetOrganizationVariable(OrgName, "METERED_API_KEYS_ENABLED", "true");

        await using var mesh = InProcessPeerMesh.Create(
            desktop: new MeshSide(Overrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(desktopStore));
                services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(desktopGh));
            }),
            laptop: new MeshSide(Overrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(laptopStore));
                services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(new UnavailableGhApiReader("gh not installed")));
                services.Replace(ServiceDescriptor.Singleton<IGhVariableWriter>(new UnavailableGhVariableWriter("gh not installed")));
            }));

        await SeedDesktopCiTokenAsync(mesh, desktopStore, SetupTokenScript.FakeToken('R', 60));

        using HttpClient laptopClient = mesh.Laptop.CreateMutatingClient();
        HttpResponseMessage checkResp = await laptopClient.PostAsJsonAsync(
            "/api/roles/check",
            new { organization = OrgName },
            Token);
        checkResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject? checkJson = await checkResp.Content.ReadFromJsonAsync<JsonObject>(Token);
        checkJson!["roles"]!.AsArray().Count.ShouldBeGreaterThan(0);

        HttpResponseMessage killResp = await laptopClient.PostAsJsonAsync(
            "/api/kill-switches",
            new { name = "METERED_API_KEYS_ENABLED", org = OrgName, value = false },
            Token);
        killResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        mesh.Desktop.Variables.Calls.Count.ShouldBe(1);

        desktopGh.SetSecretAccess(OrgName, "MAIN_CLAUDE_CODE_OAUTH_TOKEN");
        mesh.SentRequests.Clear();
        using HttpClient desktopClient = mesh.Desktop.CreateMutatingClient();
        HttpResponseMessage localAssign = await desktopClient.PostAsJsonAsync(
            "/api/accounts/" + Uri.EscapeDataString(AlphaEmail) + "/assign",
            new { role = new { prefix = "MAIN", organization = OrgName }, halves = "token" },
            Token);
        localAssign.StatusCode.ShouldBe(HttpStatusCode.OK);
        mesh.SentRequests.ShouldNotContain(static req => req.Operation.Contains("/assign", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OfflinePeerFallsBackCleanlyToLocalRefusalWithZero503Lockout()
    {
        var desktopStore = new InMemorySecretStore();
        var laptopStore = new InMemorySecretStore();

        await using var mesh = InProcessPeerMesh.Create(
            desktop: new MeshSide(Overrides: services => services.Replace(ServiceDescriptor.Singleton<ISecretStore>(desktopStore))),
            laptop: new MeshSide(Overrides: services => services.Replace(ServiceDescriptor.Singleton<ISecretStore>(laptopStore))));

        await SeedDesktopCiTokenAsync(mesh, desktopStore, SetupTokenScript.FakeToken('O', 60));

        mesh.Disconnected = true;
        using HttpClient laptopClient = mesh.Laptop.CreateMutatingClient();
        HttpResponseMessage response = await laptopClient.PostAsJsonAsync(
            "/api/accounts/" + Uri.EscapeDataString(AlphaEmail) + "/assign",
            new { role = new { prefix = "MAIN", organization = OrgName }, halves = "token" },
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject? refusal = await response.Content.ReadFromJsonAsync<JsonObject>(Token);
        refusal!["refusal"]!.GetValue<string>().ShouldBe("NoStoredToken");
    }

    [Fact]
    public async Task HostWithWorkingLocalGhAndZeroStoredSecretsRunsRolesCheckAndKillSwitchesLocally()
    {
        var desktopStore = new InMemorySecretStore();
        var laptopStore = new InMemorySecretStore();
        var laptopGh = new StubGhApiReader();
        laptopGh.SetOrganizationSecrets(OrgName, "MAIN_CLAUDE_CODE_OAUTH_TOKEN");
        laptopGh.SetOrganizationVariable(OrgName, "METERED_API_KEYS_ENABLED", "true");

        await using var mesh = InProcessPeerMesh.Create(
            desktop: new MeshSide(Overrides: services => services.Replace(ServiceDescriptor.Singleton<ISecretStore>(desktopStore))),
            laptop: new MeshSide(Overrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(laptopStore));
                services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(laptopGh));
            }));

        await SeedDesktopCiTokenAsync(mesh, desktopStore, SetupTokenScript.FakeToken('Z', 60));

        mesh.SentRequests.Clear();
        using HttpClient laptopClient = mesh.Laptop.CreateMutatingClient();

        HttpResponseMessage checkResp = await laptopClient.PostAsJsonAsync(
            "/api/roles/check",
            new { organization = OrgName },
            Token);
        checkResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject? checkJson = await checkResp.Content.ReadFromJsonAsync<JsonObject>(Token);
        checkJson!["roles"]!.AsArray().Count.ShouldBeGreaterThan(0);

        HttpResponseMessage killResp = await laptopClient.PostAsJsonAsync(
            "/api/kill-switches",
            new { name = "METERED_API_KEYS_ENABLED", org = OrgName, value = false },
            Token);
        killResp.StatusCode.ShouldBe(HttpStatusCode.OK);

        mesh.Laptop.Variables.Calls.Count.ShouldBe(1);
        mesh.Desktop.Variables.Calls.ShouldBeEmpty();
        mesh.SentRequests.ShouldNotContain(static req =>
            req.Operation.Contains("/roles/check", StringComparison.Ordinal)
            || req.Operation.Contains("/kill-switches", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PeerWithoutGhRefusesDelegatedRoleCheckAndKillSwitchWith503AllowingFailover()
    {
        await using var mesh = InProcessPeerMesh.Create(
            desktop: new MeshSide(Overrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(new UnavailableGhApiReader("gh missing on desktop")));
                services.Replace(ServiceDescriptor.Singleton<IGhVariableWriter>(new UnavailableGhVariableWriter("gh missing on desktop")));
            }),
            laptop: new MeshSide(Overrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(new UnavailableGhApiReader("gh missing on laptop")));
                services.Replace(ServiceDescriptor.Singleton<IGhVariableWriter>(new UnavailableGhVariableWriter("gh missing on laptop")));
            }));

        (await mesh.Laptop.Services.GetRequiredService<PeerSynchronizer>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();

        FleetCiDelegator delegation = mesh.Laptop.Services.GetRequiredService<FleetCiDelegator>();
        IResult? delegatedCheck = await delegation.TryDelegateRoleCheckAsync(
            new JsonObject { ["organization"] = OrgName },
            new UnavailableGhApiReader("gh missing on laptop"),
            Token);
        delegatedCheck.ShouldBeNull();

        IResult? delegatedKill = await delegation.TryDelegateKillSwitchAsync(
            new JsonObject { ["name"] = "METERED_API_KEYS_ENABLED", ["org"] = OrgName, ["value"] = false },
            new UnavailableGhApiReader("gh missing on laptop"),
            new UnavailableGhVariableWriter("gh missing on laptop"),
            Token);
        delegatedKill.ShouldBeNull();
    }

    private static async Task SeedDesktopCiTokenAsync(InProcessPeerMesh mesh, InMemorySecretStore desktopStore, string token)
    {
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        await desktopStore.WriteAsync(SecretKind.CiToken, alpha, token, Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha) { CiTokenStoredOn = new DateOnly(2026, 9, 7) }),
            Token);
        (await mesh.Laptop.Services.GetRequiredService<PeerSynchronizer>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();
    }

    private sealed class StubGhApiReader : IGhApiReader
    {
        private readonly Dictionary<string, JsonNode> _responses = [with(StringComparer.OrdinalIgnoreCase)];

        public void SetSecretAccess(string organization, string secretName)
        {
            _responses[$"orgs/{organization}/actions/secrets/{secretName}"] = new JsonObject
            {
                ["name"] = secretName,
                ["visibility"] = "all",
            };
        }

        public void SetOrganizationSecrets(string organization, params string[] names)
        {
            JsonArray secrets = [];
            foreach (string name in names)
            {
                secrets.Add(new JsonObject
                {
                    ["name"] = name,
                    ["updated_at"] = "2026-09-07T12:00:00Z",
                });
            }

            _responses[$"orgs/{organization}/actions/secrets?per_page=100&page=1"] = new JsonObject
            {
                ["total_count"] = names.Length,
                ["secrets"] = secrets,
            };
        }

        public void SetOrganizationVariable(string organization, string name, string value)
        {
            _responses[$"orgs/{organization}/actions/variables/{name}"] = new JsonObject
            {
                ["name"] = name,
                ["value"] = value,
                ["visibility"] = "all",
            };
        }

        public Task<Result<JsonNode, GhApiFailure>> GetAsync(string path, CancellationToken cancellationToken)
        {
            if (_responses.TryGetValue(path, out JsonNode? response))
            {
                return Task.FromResult(Result<JsonNode, GhApiFailure>.Success(response.DeepClone()));
            }

            return Task.FromResult(Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("not found: " + path, RateLimited: false, Status: 404)));
        }
    }
}
