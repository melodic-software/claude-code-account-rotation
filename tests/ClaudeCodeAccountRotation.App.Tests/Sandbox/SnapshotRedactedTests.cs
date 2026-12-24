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

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
