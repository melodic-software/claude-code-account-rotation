using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Cli;
using ClaudeCodeAccountRotation.App.Sandbox;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.App.Tests.Sandbox;

public sealed class SnapshotRedactedTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ccar-snapshot-redacted-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task SnapshotRedactedReadsOnlyDashboardAndStatusAnonymizesPiiAndOutputsLoadableScenario()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<(HttpMethod Method, string Path)> requests = [];

        string fakeHostPath = string.Join('\\', "D:", "workstation-data", "profiles", "alice.smith@realcorp.com");
        string fakePosixPath = string.Join('/', string.Empty, "var", "local-data", "profiles", "alice.smith@realcorp.com");
        string fakeProfilePath = string.Join('\\', "D:", "workstation-data", "secret-path");

        JsonObject liveDashboard = new()
        {
            ["capturedAt"] = "2026-09-07T12:00:00Z",
            ["machineId"] = "alice-workstation-01",
            ["machineLabel"] = "Alice Desktop PC",
            ["localSide"] = "windows",
            ["banner"] = "Warning for alice.smith@realcorp.com at " + fakeHostPath,
            ["warnings"] = new JsonArray("Secret path " + fakePosixPath),
            ["liveAccount"] = new JsonObject
            {
                ["email"] = "alice.smith@realcorp.com",
                ["hasCredentials"] = true,
                ["fingerprint"] = "deadbeef1234567890abcdef",
            },
            ["laneCatalog"] = new JsonObject
            {
                ["configured"] = true,
                ["organization"] = "real-secret-org",
                ["roles"] = new JsonArray(new JsonObject
                {
                    ["id"] = "intake",
                    ["prefix"] = "INTAKE",
                    ["organization"] = "real-secret-org",
                    ["tokenSecret"] = "INTAKE_CLAUDE_CODE_OAUTH_TOKEN",
                    ["keySecret"] = "INTAKE_CLAUDE_API_KEY",
                    ["keyed"] = true,
                    ["category"] = "intake",
                }),
            },
            ["accounts"] = new JsonArray(
                new JsonObject
                {
                    ["email"] = "alice.smith@realcorp.com",
                    ["isLive"] = true,
                    ["hasCredentials"] = true,
                    ["folder"] = fakeHostPath,
                    ["usage"] = new JsonObject
                    {
                        ["limits"] = new JsonArray(
                            new JsonObject { ["kind"] = "session", ["percent"] = 15, ["resetsAt"] = "2026-09-07T15:00:00Z", ["severity"] = "ok" },
                            new JsonObject { ["kind"] = "weekly_all", ["percent"] = 25, ["resetsAt"] = "2026-09-10T12:00:00Z", ["severity"] = "ok" }),
                    },
                    ["roster"] = new JsonObject
                    {
                        ["email"] = "alice.smith@realcorp.com",
                        ["alias"] = "Alice Personal Card",
                        ["browser"] = "chrome",
                        ["browserProfileDirectory"] = "Profile 1",
                        ["paused"] = false,
                        ["notes"] = "Billed to Visa 4242 sk-ant-api03-LEAKED",
                        ["consoleApiKeySetOn"] = "2026-09-01",
                        ["ciTokenStoredOn"] = "2026-09-01",
                        ["costSettingsConfirmedOn"] = "2026-09-01",
                        ["apiCreditResetDay"] = 1,
                        ["ciRoles"] = new JsonArray(new JsonObject
                        {
                            ["name"] = "INTAKE",
                            ["prefix"] = "INTAKE",
                            ["organization"] = "real-secret-org",
                            ["tokenSecret"] = "INTAKE_CLAUDE_CODE_OAUTH_TOKEN",
                            ["keySecret"] = "INTAKE_CLAUDE_API_KEY",
                            ["tokenSetOn"] = "2026-09-01",
                            ["keySetOn"] = "2026-09-01",
                        }),
                    },
                },
                new JsonObject
                {
                    ["email"] = "bob.jones@realcorp.com",
                    ["isLive"] = false,
                    ["hasCredentials"] = true,
                    ["folder"] = string.Join('\\', "D:", "workstation-data", "profiles", "bob.jones@realcorp.com"),
                    ["usage"] = new JsonObject
                    {
                        ["limits"] = new JsonArray(
                            new JsonObject { ["kind"] = "weekly_all", ["percent"] = 88, ["resetsAt"] = "2026-09-11T12:00:00Z", ["severity"] = "warning" }),
                    },
                    ["roster"] = new JsonObject
                    {
                        ["email"] = "bob.jones@realcorp.com",
                        ["alias"] = "Bob Backup",
                        ["browser"] = "edge",
                        ["browserProfileDirectory"] = fakeProfilePath,
                        ["paused"] = true,
                        ["notes"] = "PRIVATE NOTE DO NOT EXPORT",
                    },
                }),
        };

        JsonObject liveStatus = new()
        {
            ["machineId"] = "alice-workstation-01",
            ["machineLabel"] = "Alice Desktop PC",
            ["localSide"] = "windows",
            ["activeSides"] = new JsonArray(
                new JsonObject { ["machineId"] = "alice-workstation-01", ["side"] = "windows", ["account"] = "alice.smith@realcorp.com" },
                new JsonObject { ["machineId"] = "alice-workstation-01", ["side"] = "wsl", ["account"] = "alice.smith@realcorp.com" }),
        };

        using StubHandler handler = new((req, _) =>
        {
            requests.Add((req.Method, req.RequestUri!.AbsolutePath));
            string body = req.RequestUri.AbsolutePath switch
            {
                "/api/dashboard" => liveDashboard.ToJsonString(),
                "/api/status" => liveStatus.ToJsonString(),
                _ => "{}",
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        });

        using HttpClient client = new(handler);
        using StringWriter stdout = new();
        using StringWriter stderr = new();

        int exit = await CliSnapshotCommand.RunSnapshotRedactedAsync(
            [],
            client,
            ("http://127.0.0.1:48211", "leader-token"),
            stdout,
            stderr,
            ct);

        exit.ShouldBe(0, stderr.ToString());
        requests.ShouldBe([(HttpMethod.Get, "/api/dashboard"), (HttpMethod.Get, "/api/status")]);

        string output = stdout.ToString();
        output.ShouldNotContain("alice.smith", Case.Insensitive);
        output.ShouldNotContain("bob.jones", Case.Insensitive);
        output.ShouldNotContain("realcorp", Case.Insensitive);
        output.ShouldNotContain("workstation-data", Case.Insensitive);
        output.ShouldNotContain("alice-workstation", Case.Insensitive);
        output.ShouldNotContain("real-secret-org", Case.Insensitive);
        output.ShouldNotContain("Visa 4242", Case.Insensitive);
        output.ShouldNotContain("PRIVATE NOTE", Case.Insensitive);
        output.ShouldNotContain("deadbeef", Case.Insensitive);
        output.ShouldNotContain("LEAKED", Case.Insensitive);

        output.ShouldContain("acct-01@sandbox.test");
        output.ShouldContain("acct-02@sandbox.test");
        output.ShouldContain("machine-01");
        output.ShouldContain("sandbox-org");

        Result<SandboxScenario, string> parsed = SandboxScenario.Parse(output);
        parsed.IsSuccess.ShouldBeTrue(parsed.IsFailure ? parsed.Error : string.Empty);
        parsed.Value.Accounts.Count.ShouldBe(2);
        IReadOnlyList<string>? holders = parsed.Value.Accounts[0].SecondaryHolders;
        holders.ShouldNotBeNull();
        holders.ShouldContain("wsl");
        parsed.Value.Accounts[1].BrowserProfileDirectory.ShouldBeNull();

        string sandboxDir = Path.Combine(_root, "from-snapshot");
        ClaudeCodeAccountRotationConfiguration config = SandboxOptions.BuildConfiguration(sandboxDir, 0, parsed.Value);
        await SandboxComposition.SeedSandboxFilesAsync(config, parsed.Value, ct);
        File.Exists(Path.Combine(config.AppDataDirectory, "roster.json")).ShouldBeTrue();
    }

    [Fact]
    public async Task SnapshotRedactedWritesToOutputFileAndRejectsUnknownFlags()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using StubHandler handler = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"accounts":[],"capturedAt":"2026-09-07T12:00:00Z"}""", Encoding.UTF8, "application/json"),
        }));
        using HttpClient client = new(handler);
        using StringWriter stdout = new();
        using StringWriter stderr = new();

        string outFile = Path.Combine(_root, "out", "snapshot.json");
        int ok = await CliSnapshotCommand.RunSnapshotRedactedAsync(
            ["--output", outFile],
            client,
            ("http://127.0.0.1:48211", "tok"),
            stdout,
            stderr,
            ct);
        ok.ShouldBe(0, stderr.ToString());
        File.Exists(outFile).ShouldBeTrue();

        int bad = await CliSnapshotCommand.RunSnapshotRedactedAsync(
            ["--bogus"],
            client,
            ("http://127.0.0.1:48211", "tok"),
            stdout,
            stderr,
            ct);
        bad.ShouldBe(2);
    }

    [Fact]
    public void SnapshotRedactedAllowlistsProfileDirectoriesRolePrefixesAndSideNames()
    {
        JsonObject dashboard = new()
        {
            ["capturedAt"] = "2026-09-07T12:00:00Z",
            ["localSide"] = "windows",
            ["laneCatalog"] = new JsonObject
            {
                ["configured"] = true,
                ["organization"] = "acme-secret-org",
                ["roles"] = new JsonArray(
                    new JsonObject
                    {
                        ["id"] = "intake",
                        ["prefix"] = "INTAKE",
                        ["organization"] = "acme-secret-org",
                        ["keyed"] = true,
                        ["category"] = "intake",
                    },
                    new JsonObject
                    {
                        ["id"] = "acme-payroll",
                        ["prefix"] = "ACME_PAYROLL",
                        ["organization"] = "acme-secret-org",
                        ["keyed"] = true,
                        ["category"] = "secret-billing-team",
                    },
                    new JsonObject
                    {
                        ["id"] = "zeta-ops",
                        ["prefix"] = "ZETA_OPS",
                        ["organization"] = "acme-secret-org",
                        ["keyed"] = false,
                        ["category"] = "review",
                    }),
            },
            ["accounts"] = new JsonArray(
                new JsonObject
                {
                    ["email"] = "a@realcorp.com",
                    ["isLive"] = true,
                    ["hasCredentials"] = true,
                    ["roster"] = new JsonObject
                    {
                        ["email"] = "a@realcorp.com",
                        ["browser"] = "chrome",
                        ["browserProfileDirectory"] = "Default",
                        ["ciRoles"] = new JsonArray(
                            new JsonObject
                            {
                                ["prefix"] = "INTAKE",
                                ["organization"] = "acme-secret-org",
                                ["keySecret"] = "INTAKE_CLAUDE_API_KEY",
                            },
                            new JsonObject
                            {
                                ["prefix"] = "ACME_PAYROLL",
                                ["organization"] = "acme-secret-org",
                                ["keySecret"] = "ACME_PAYROLL_CLAUDE_API_KEY",
                            }),
                    },
                },
                new JsonObject
                {
                    ["email"] = "b@realcorp.com",
                    ["isLive"] = false,
                    ["hasCredentials"] = true,
                    ["roster"] = new JsonObject
                    {
                        ["email"] = "b@realcorp.com",
                        ["browser"] = "chrome",
                        ["browserProfileDirectory"] = "AliceCorp-Work",
                        ["ciRoles"] = new JsonArray(
                            new JsonObject
                            {
                                ["prefix"] = "ZETA_OPS",
                                ["organization"] = "acme-secret-org",
                            }),
                    },
                },
                new JsonObject
                {
                    ["email"] = "c@realcorp.com",
                    ["isLive"] = false,
                    ["hasCredentials"] = true,
                    ["roster"] = new JsonObject
                    {
                        ["email"] = "c@realcorp.com",
                        ["browser"] = "chrome",
                        ["browserProfileDirectory"] = "AliceCorp-Work",
                    },
                },
                new JsonObject
                {
                    ["email"] = "d@realcorp.com",
                    ["isLive"] = false,
                    ["hasCredentials"] = true,
                    ["roster"] = new JsonObject
                    {
                        ["email"] = "d@realcorp.com",
                        ["browser"] = "edge",
                        ["browserProfileDirectory"] = "BobPersonal",
                    },
                }),
        };

        JsonObject status = new()
        {
            ["localSide"] = "windows",
            ["activeSides"] = new JsonArray(
                new JsonObject { ["side"] = "windows", ["account"] = "a@realcorp.com" },
                new JsonObject { ["side"] = "wsl", ["account"] = "a@realcorp.com" },
                new JsonObject { ["side"] = "alice-ubuntu-corp", ["account"] = "a@realcorp.com" },
                new JsonObject { ["side"] = "bob-macbook-pro", ["account"] = "b@realcorp.com" }),
        };

        SandboxScenario redacted = CliSnapshotCommand.RedactToScenario(dashboard, status);
        string json = redacted.ToJson().ToJsonString();

        json.ShouldNotContain("AliceCorp", Case.Insensitive);
        json.ShouldNotContain("BobPersonal", Case.Insensitive);
        json.ShouldNotContain("INTAKE", Case.Insensitive);
        json.ShouldNotContain("ACME_PAYROLL", Case.Insensitive);
        json.ShouldNotContain("ZETA_OPS", Case.Insensitive);
        json.ShouldNotContain("secret-billing-team", Case.Insensitive);
        json.ShouldNotContain("alice-ubuntu-corp", Case.Insensitive);
        json.ShouldNotContain("bob-macbook-pro", Case.Insensitive);

        redacted.Accounts[0].BrowserProfileDirectory.ShouldBe("Default");
        redacted.Accounts[1].BrowserProfileDirectory.ShouldBe("Profile 01");
        redacted.Accounts[2].BrowserProfileDirectory.ShouldBe("Profile 01");
        redacted.Accounts[3].BrowserProfileDirectory.ShouldBe("Profile 02");

        redacted.Accounts[0].CiRoles.Select(static r => r.Prefix).ShouldBe(["ROLE_02", "ROLE_01"]);
        redacted.Accounts[1].CiRoles.Select(static r => r.Prefix).ShouldBe(["ROLE_03"]);
        redacted.LaneCatalog["roles"]!.AsArray()
            .Select(static role => (role!["secretPrefix"]!.GetValue<string>(), role["category"]!.GetValue<string>()))
            .ShouldBe([("ROLE_02", "category-01"), ("ROLE_01", "category-03"), ("ROLE_03", "category-02")]);
        redacted.OrgSecrets.ShouldContain(static s => s.Name == "ROLE_01_CLAUDE_CODE_OAUTH_TOKEN");
        redacted.OrgSecrets.ShouldContain(static s => s.Name == "ROLE_01_CLAUDE_API_KEY");
        redacted.OrgSecrets.ShouldContain(static s => s.Name == "ROLE_02_CLAUDE_CODE_OAUTH_TOKEN");
        redacted.OrgSecrets.ShouldContain(static s => s.Name == "ROLE_02_CLAUDE_API_KEY");
        redacted.OrgSecrets.ShouldContain(static s => s.Name == "ROLE_03_CLAUDE_CODE_OAUTH_TOKEN");

        redacted.Accounts[0].SecondaryHolders.ShouldBe(["wsl"]);
        redacted.Accounts[1].SecondaryHolders.ShouldBeNull();
    }

    [Fact]
    public void SnapshotRedactedDerivesPrimaryOrgFromLaneCatalogEvenWhenItSortsSecond()
    {
        JsonObject dashboard = new()
        {
            ["capturedAt"] = "2026-09-07T12:00:00Z",
            ["localSide"] = "windows",
            ["laneCatalog"] = new JsonObject
            {
                ["configured"] = true,
                ["organization"] = "zeta-catalog-org",
                ["roles"] = new JsonArray(new JsonObject
                {
                    ["id"] = "intake",
                    ["prefix"] = "INTAKE",
                    ["organization"] = "zeta-catalog-org",
                    ["keyed"] = false,
                    ["category"] = "intake",
                }),
            },
            ["accounts"] = new JsonArray(
                new JsonObject
                {
                    ["email"] = "a@realcorp.com",
                    ["isLive"] = true,
                    ["hasCredentials"] = true,
                    ["roster"] = new JsonObject
                    {
                        ["email"] = "a@realcorp.com",
                        ["ciRoles"] = new JsonArray(
                            new JsonObject
                            {
                                ["prefix"] = "REVIEWS",
                                ["organization"] = "alpha-other-org",
                            },
                            new JsonObject
                            {
                                ["prefix"] = "INTAKE",
                                ["organization"] = "zeta-catalog-org",
                            }),
                    },
                }),
        };

        JsonObject status = new()
        {
            ["machineId"] = "local-machine-01",
            ["localSide"] = "windows",
            ["activeSides"] = new JsonArray(),
        };

        SandboxScenario redacted = CliSnapshotCommand.RedactToScenario(dashboard, status);

        redacted.Organization.ShouldBe("sandbox-org-02");
        redacted.LaneCatalog["org"]!.GetValue<string>().ShouldBe("sandbox-org-02");
        redacted.LaneRepositories.ShouldAllBe(static r => r.StartsWith("sandbox-org-02/", StringComparison.Ordinal));
        redacted.OrgKillSwitches.ShouldAllBe(static sw => sw.Organization == "sandbox-org-02");
        redacted.Accounts[0].CiRoles.Single(static r => r.Prefix == "ROLE_02").Organization.ShouldBe("sandbox-org");
        redacted.Accounts[0].CiRoles.Single(static r => r.Prefix == "ROLE_01").Organization.ShouldBe("sandbox-org-02");
    }

    [Fact]
    public void SnapshotRedactedSkipsRemotePeerActiveSidesInSecondaryHolders()
    {
        JsonObject dashboard = new()
        {
            ["capturedAt"] = "2026-09-07T12:00:00Z",
            ["machineId"] = "local-machine-01",
            ["localSide"] = "windows",
            ["accounts"] = new JsonArray(
                new JsonObject
                {
                    ["email"] = "a@realcorp.com",
                    ["isLive"] = true,
                    ["hasCredentials"] = true,
                },
                new JsonObject
                {
                    ["email"] = "b@realcorp.com",
                    ["isLive"] = false,
                    ["hasCredentials"] = true,
                }),
        };

        JsonObject status = new()
        {
            ["machineId"] = "local-machine-01",
            ["localSide"] = "windows",
            ["activeSides"] = new JsonArray(
                new JsonObject { ["machineId"] = "local-machine-01", ["side"] = "windows", ["account"] = "a@realcorp.com" },
                new JsonObject { ["machineId"] = "local-machine-01", ["side"] = "wsl", ["account"] = "a@realcorp.com" },
                new JsonObject { ["machineId"] = "remote-peer-02", ["side"] = "local", ["account"] = "a@realcorp.com" },
                new JsonObject { ["machineId"] = "remote-peer-02", ["side"] = "wsl", ["account"] = "b@realcorp.com" }),
        };

        SandboxScenario redacted = CliSnapshotCommand.RedactToScenario(dashboard, status);

        redacted.Accounts[0].SecondaryHolders.ShouldBe(["wsl"]);
        redacted.Accounts[1].SecondaryHolders.ShouldBeNull();
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
