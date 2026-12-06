using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

/// <summary>
/// The kill switches: read on the Check roles click, three organization
/// switches the page may flip and one repository switch it only shows, and a
/// toggle that sends only the value of an organization variable that exists.
/// </summary>
public sealed class KillSwitchEndpointTests
{
    private const string HolderEmail = "holder@example.com";

    private static readonly Uri _check = new("/api/roles/check", UriKind.Relative);
    private static readonly Uri _toggle = new("/api/kill-switches", UriKind.Relative);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<(AppFactory Factory, SpyReader Reader, SpyWriter Writer)> StartAsync(params string[] laneRepositories)
    {
        AppFactory factory = new();
        if (laneRepositories.Length > 0)
        {
            JsonObject configuration = JsonNode.Parse(await File.ReadAllTextAsync(factory.ConfigPath, Token))!.AsObject();
            configuration["laneRepositories"] = new JsonArray([.. laneRepositories.Select(static repository => (JsonNode)repository)]);
            await File.WriteAllTextAsync(factory.ConfigPath, configuration.ToJsonString(), Token);
        }

        SpyReader reader = new();
        SpyWriter writer = new();
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(reader));
            services.Replace(ServiceDescriptor.Singleton<IGhVariableWriter>(writer));
        };
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-live", Token);
        await factory.WriteStateFileAsync("live@example.com", Token);
        factory.Cli.Email = "live@example.com";
        return (factory, reader, writer);
    }

    /// <summary>"List organization secrets", documented shape, with one role secret.</summary>
    private static JsonObject SecretsPage() => new()
    {
        ["total_count"] = 1,
        ["secrets"] = new JsonArray(new JsonObject
        {
            ["name"] = "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN",
            ["created_at"] = "2026-01-01T00:00:00Z",
            ["updated_at"] = "2026-10-01T09:00:00Z",
            ["visibility"] = "all",
        }),
    };

    /// <summary>"Get an organization variable", documented shape: https://docs.github.com/en/rest/actions/variables#get-an-organization-variable.</summary>
    private static Result<JsonNode, GhApiFailure> Variable(string name, string value, string visibility = "all") => Result<JsonNode, GhApiFailure>.Success(new JsonObject
    {
        ["name"] = name,
        ["value"] = value,
        ["created_at"] = "2026-01-01T00:00:00Z",
        ["updated_at"] = "2026-10-01T00:00:00Z",
        ["visibility"] = visibility,
    });

    private static Result<JsonNode, GhApiFailure> NotFound() =>
        Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("GitHub answered HTTP 404", RateLimited: false, 404));

    private static Task<Roster> HoldAsync(AppFactory factory) =>
        factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster.With(new RosterEntry(AccountEmail.Parse(HolderEmail).Value).WithCiRoles(
                [new CiRoleAssignment(new CiRole("AUTOMATIONS", CiSecretScope.Organization, "octo"), new DateOnly(2026, 10, 1))])),
            Token);

    private static List<(string Name, string Owner, string? State, bool Writable, string? ToggleValue)> Switches(JsonObject body) =>
        [.. body["killSwitches"]!.AsArray().Select(static item => (
            item!["name"]!.GetValue<string>(),
            item["owner"]!.GetValue<string>(),
            item["state"]?.GetValue<string>(),
            item["writable"]!.GetValue<bool>(),
            item["toggleValue"]?.GetValue<string>()))];

    [Fact]
    public async Task TheCheckReadsTheOrganizationSwitchesAndEachLaneRepositorySwitch()
    {
        (AppFactory factory, SpyReader reader, SpyWriter writer) = await StartAsync("octo/lanes", "octo/other");
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();
        await HoldAsync(factory);
        reader.Answers.Enqueue(Result<JsonNode, GhApiFailure>.Success(SecretsPage()));
        reader.Answers.Enqueue(Variable("FACTORY_LANES_ENABLED", "true"));
        reader.Answers.Enqueue(Variable("CLAUDE_API_KEYS_DISABLED", "false"));
        reader.Answers.Enqueue(Variable("FACTORY_REVIEW_DISABLED", "true"));
        reader.Answers.Enqueue(NotFound());
        reader.Answers.Enqueue(Variable("FACTORY_LANES_REPO_ENABLED", "true"));
        reader.Answers.Enqueue(NotFound());

        using HttpResponseMessage response = await client.PostAsJsonAsync(_check, new { }, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        reader.Paths.ShouldBe([
            "orgs/octo/actions/secrets?per_page=100&page=1",
            "orgs/octo/actions/variables/FACTORY_LANES_ENABLED",
            "orgs/octo/actions/variables/CLAUDE_API_KEYS_DISABLED",
            "orgs/octo/actions/variables/FACTORY_REVIEW_DISABLED",
            "orgs/octo/actions/variables/FACTORY_SECURITY_REVIEW_DISABLED",
            "repos/octo/lanes/actions/variables/FACTORY_LANES_REPO_ENABLED",
            "repos/octo/other/actions/variables/FACTORY_LANES_REPO_ENABLED",
        ]);
        Switches((await response.Content.ReadFromJsonAsync<JsonObject>(Token))!).ShouldBe([
            ("FACTORY_LANES_ENABLED", "octo", "running", true, "false"),
            ("CLAUDE_API_KEYS_DISABLED", "octo", "running", true, "true"),
            ("FACTORY_REVIEW_DISABLED", "octo", "stopped", true, "false"),
            ("FACTORY_SECURITY_REVIEW_DISABLED", "octo", "running", true, null),
            ("FACTORY_LANES_REPO_ENABLED", "octo/lanes", "running", false, null),
            ("FACTORY_LANES_REPO_ENABLED", "octo/other", "stopped", false, null),
        ]);
        writer.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task ASwitchThatCannotBeReadSaysWhyAndShowsNoState()
    {
        (AppFactory factory, SpyReader reader, SpyWriter writer) = await StartAsync();
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();
        await HoldAsync(factory);
        reader.Answers.Enqueue(Result<JsonNode, GhApiFailure>.Success(SecretsPage()));
        reader.Answers.Enqueue(Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("GitHub answered HTTP 403", RateLimited: false, 403)));
        reader.Answers.Enqueue(Variable("CLAUDE_API_KEYS_DISABLED", "false"));
        reader.Answers.Enqueue(Variable("FACTORY_REVIEW_DISABLED", "false"));
        reader.Answers.Enqueue(Variable("FACTORY_SECURITY_REVIEW_DISABLED", "false"));

        using HttpResponseMessage response = await client.PostAsJsonAsync(_check, new { }, Token);

        JsonObject lanes = (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!["killSwitches"]![0]!.AsObject();
        lanes["state"].ShouldBeNull();
        lanes["error"]!.GetValue<string>().ShouldBe("GitHub answered HTTP 403");
        writer.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARateLimitOnASwitchEndsTheCheckAfterThatCall()
    {
        (AppFactory factory, SpyReader reader, SpyWriter writer) = await StartAsync("octo/lanes");
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();
        await HoldAsync(factory);
        reader.Answers.Enqueue(Result<JsonNode, GhApiFailure>.Success(SecretsPage()));
        reader.Answers.Enqueue(Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure(GhApiReader.RateLimitMessage, RateLimited: true, 403)));

        using HttpResponseMessage response = await client.PostAsJsonAsync(_check, new { }, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        reader.Paths.Count.ShouldBe(2);
        writer.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("FACTORY_LANES_ENABLED", "true", true, "false")]
    [InlineData("FACTORY_LANES_ENABLED", "True", false, "true")]
    [InlineData("FACTORY_LANES_ENABLED", " true", false, "true")]
    [InlineData("FACTORY_LANES_ENABLED", "false", false, "true")]
    [InlineData("FACTORY_LANES_ENABLED", null, false, null)]
    [InlineData("CLAUDE_API_KEYS_DISABLED", "false", true, "true")]
    [InlineData("CLAUDE_API_KEYS_DISABLED", "true", false, "false")]
    [InlineData("CLAUDE_API_KEYS_DISABLED", null, true, null)]
    [InlineData("FACTORY_REVIEW_DISABLED", "false", true, "true")]
    [InlineData("FACTORY_REVIEW_DISABLED", "False", true, "true")]
    [InlineData("FACTORY_REVIEW_DISABLED", " false", true, "true")]
    [InlineData("FACTORY_REVIEW_DISABLED", "true", false, "false")]
    [InlineData("FACTORY_REVIEW_DISABLED", null, true, null)]
    [InlineData("FACTORY_SECURITY_REVIEW_DISABLED", "false", true, "true")]
    [InlineData("FACTORY_SECURITY_REVIEW_DISABLED", "False", true, "true")]
    [InlineData("FACTORY_SECURITY_REVIEW_DISABLED", " false", true, "true")]
    [InlineData("FACTORY_SECURITY_REVIEW_DISABLED", "true", false, "false")]
    [InlineData("FACTORY_SECURITY_REVIEW_DISABLED", null, true, null)]
    [InlineData("FACTORY_LANES_REPO_ENABLED", "true", true, null)]
    [InlineData("FACTORY_LANES_REPO_ENABLED", "True", false, null)]
    [InlineData("FACTORY_LANES_REPO_ENABLED", " true", false, null)]
    [InlineData("FACTORY_LANES_REPO_ENABLED", "false", false, null)]
    [InlineData("FACTORY_LANES_REPO_ENABLED", null, false, null)]
    public async Task EachSwitchReadsRunningOrStoppedByItsOwnRule(string name, string? value, bool running, string? expectedToggleValue)
    {
        KillSwitch kill = KillSwitches.All.Single(candidate => candidate.Name == name);
        SpyReader reader = new();
        reader.Answers.Enqueue(value is null ? NotFound() : Variable(name, value));

        var view = KillSwitchView.Of(kill, "octo", await reader.GetVariableAsync(kill.PathIn("octo"), Token));

        view.State.ShouldBe(running ? "running" : "stopped");
        view.Exists.ShouldBe(value is not null);
        view.ToggleValue.ShouldBe(expectedToggleValue);
    }

    [Theory]
    [InlineData("FACTORY_LANES_REPO_ENABLED")]
    [InlineData("factory_lanes_enabled")]
    [InlineData(" FACTORY_LANES_ENABLED")]
    [InlineData("SOME_OTHER_VARIABLE")]
    [InlineData("")]
    public async Task ANameOutsideTheWritableOrganizationSwitchesIsRefusedWithNoGhCall(string name)
    {
        (AppFactory factory, SpyReader reader, SpyWriter writer) = await StartAsync();
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(_toggle, new { org = "octo", name, value = "true" }, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        writer.Calls.ShouldBeEmpty();
        reader.Paths.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("\"True\"")]
    [InlineData("\" true\"")]
    [InlineData("\"false \"")]
    [InlineData("\"yes\"")]
    [InlineData("1")]
    [InlineData("null")]
    public async Task AValueThatIsNotExactlyTrueOrFalseIsRefusedWithNoGhCall(string json)
    {
        var value = JsonNode.Parse(json);
        (AppFactory factory, SpyReader reader, SpyWriter writer) = await StartAsync();
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            _toggle,
            new JsonObject { ["org"] = "octo", ["name"] = "FACTORY_LANES_ENABLED", ["value"] = value },
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        writer.Calls.ShouldBeEmpty();
        reader.Paths.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnOrganizationThatIsNotALoginIsRefusedWithNoGhCall()
    {
        (AppFactory factory, SpyReader reader, SpyWriter writer) = await StartAsync();
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(_toggle, new { org = "octo/../repos/octo/lanes", name = "FACTORY_LANES_ENABLED", value = "false" }, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        writer.Calls.ShouldBeEmpty();
        reader.Paths.ShouldBeEmpty();
    }

    [Fact]
    public async Task AToggleReadsTheVisibilityWritesTheValueWithItThenReadsTheSwitchBack()
    {
        (AppFactory factory, SpyReader reader, SpyWriter writer) = await StartAsync();
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();
        reader.Answers.Enqueue(Variable("FACTORY_LANES_ENABLED", "true", "private"));
        reader.Answers.Enqueue(Variable("FACTORY_LANES_ENABLED", "false", "private"));

        using HttpResponseMessage response = await client.PostAsJsonAsync(_toggle, new { org = "octo", name = "FACTORY_LANES_ENABLED", value = "false" }, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        writer.Calls.Count.ShouldBe(1);
        writer.Calls[0].ShouldBe(("octo", "FACTORY_LANES_ENABLED", "false", "private", ""));
        reader.Paths.ShouldBe(["orgs/octo/actions/variables/FACTORY_LANES_ENABLED", "orgs/octo/actions/variables/FACTORY_LANES_ENABLED"]);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        body["state"]!.GetValue<string>().ShouldBe("stopped");
        body["value"]!.GetValue<string>().ShouldBe("false");
        body["toggleValue"]!.GetValue<string>().ShouldBe("true");
        factory.Logs.Lines.ShouldContain("Information kill switch FACTORY_LANES_ENABLED in org octo set to False ");
    }

    [Fact]
    public async Task TheVariableWriteIsHandedATokenTheRequestCannotCancel()
    {
        (AppFactory factory, SpyReader reader, SpyWriter writer) = await StartAsync();
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();
        reader.Answers.Enqueue(Variable("FACTORY_LANES_ENABLED", "true"));
        reader.Answers.Enqueue(Variable("FACTORY_LANES_ENABLED", "false"));

        using HttpResponseMessage response = await client.PostAsJsonAsync(_toggle, new { org = "octo", name = "FACTORY_LANES_ENABLED", value = "false" }, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        writer.Cancellable.ShouldBe([false]);
    }

    [Fact]
    public async Task ASelectedVariableSendsBackEveryRepositoryId()
    {
        (AppFactory factory, SpyReader reader, SpyWriter writer) = await StartAsync();
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();
        reader.Answers.Enqueue(Variable("FACTORY_REVIEW_DISABLED", "false", "selected"));
        reader.Answers.Enqueue(Result<JsonNode, GhApiFailure>.Success(new JsonObject
        {
            ["total_count"] = 2,
            ["repositories"] = new JsonArray(
                new JsonObject { ["id"] = 1296269, ["name"] = "lanes", ["full_name"] = "octo/lanes" },
                new JsonObject { ["id"] = 1296270, ["name"] = "other", ["full_name"] = "octo/other" }),
        }));
        reader.Answers.Enqueue(Variable("FACTORY_REVIEW_DISABLED", "true", "selected"));

        using HttpResponseMessage response = await client.PostAsJsonAsync(_toggle, new { org = "octo", name = "FACTORY_REVIEW_DISABLED", value = true }, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        writer.Calls.Count.ShouldBe(1);
        writer.Calls[0].ShouldBe(("octo", "FACTORY_REVIEW_DISABLED", "true", "selected", "1296269,1296270"));
        reader.Paths[1].ShouldBe("orgs/octo/actions/variables/FACTORY_REVIEW_DISABLED/repositories?per_page=100&page=1");
    }

    [Fact]
    public async Task AVisibilityReadThatFailsWritesNothing()
    {
        (AppFactory factory, SpyReader reader, SpyWriter writer) = await StartAsync();
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();
        reader.Answers.Enqueue(Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("GitHub answered HTTP 403", RateLimited: false, 403)));

        using HttpResponseMessage response = await client.PostAsJsonAsync(_toggle, new { org = "octo", name = "FACTORY_LANES_ENABLED", value = "false" }, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!["error"]!.GetValue<string>().ShouldStartWith("nothing was written");
        writer.Calls.ShouldBeEmpty();
        factory.Logs.Lines.ShouldContain("Warning kill switch FACTORY_LANES_ENABLED in org octo not set to False: GitHub answered HTTP 403 ");
    }

    [Fact]
    public async Task ASelectedVariableWhoseRepositoriesCannotBeListedWritesNothing()
    {
        (AppFactory factory, SpyReader reader, SpyWriter writer) = await StartAsync();
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();
        reader.Answers.Enqueue(Variable("FACTORY_LANES_ENABLED", "true", "selected"));
        reader.Answers.Enqueue(Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("GitHub answered HTTP 500", RateLimited: false, 500)));

        using HttpResponseMessage response = await client.PostAsJsonAsync(_toggle, new { org = "octo", name = "FACTORY_LANES_ENABLED", value = "false" }, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        writer.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task AVariableThatDoesNotExistIsReportedAndNothingIsWritten()
    {
        (AppFactory factory, SpyReader reader, SpyWriter writer) = await StartAsync();
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();
        reader.Answers.Enqueue(NotFound());

        using HttpResponseMessage response = await client.PostAsJsonAsync(_toggle, new { org = "octo", name = "FACTORY_REVIEW_DISABLED", value = false }, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        string error = (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!["error"]!.GetValue<string>();
        error.ShouldContain("not set in org octo or not visible to this sign-in");
        error.ShouldContain("never creates it");
        writer.Calls.ShouldBeEmpty();
        reader.Paths.ShouldBe(["orgs/octo/actions/variables/FACTORY_REVIEW_DISABLED"]);
    }

    [Fact]
    public async Task ANotFoundOnThePatchIsReportedWithNoReRead()
    {
        (AppFactory factory, SpyReader reader, SpyWriter writer) = await StartAsync();
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();
        reader.Answers.Enqueue(Variable("FACTORY_REVIEW_DISABLED", "false", "all"));
        writer.Answer = Result<Unit, GhApiFailure>.Failure(new GhApiFailure("GitHub answered HTTP 404: the variable does not exist", RateLimited: false, 404));

        using HttpResponseMessage response = await client.PostAsJsonAsync(_toggle, new { org = "octo", name = "FACTORY_REVIEW_DISABLED", value = false }, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        writer.Calls.Count.ShouldBe(1);
        reader.Paths.Count.ShouldBe(1);
        factory.Logs.Lines.ShouldContain(line => line.StartsWith("Warning kill switch FACTORY_REVIEW_DISABLED in org octo not set to False: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARateLimitOnToggleIsAConflictWithNoReRead()
    {
        (AppFactory factory, SpyReader reader, SpyWriter writer) = await StartAsync();
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();
        reader.Answers.Enqueue(Variable("FACTORY_LANES_ENABLED", "false", "all"));
        writer.Answer = Result<Unit, GhApiFailure>.Failure(new GhApiFailure(GhApiReader.RateLimitMessage, RateLimited: true, 403));

        using HttpResponseMessage response = await client.PostAsJsonAsync(_toggle, new { org = "octo", name = "FACTORY_LANES_ENABLED", value = "true" }, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        writer.Calls.Count.ShouldBe(1);
        reader.Paths.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AFollowerHasNoToggleRoute()
    {
        await using FollowerAppFactory factory = new();
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(_toggle, new { org = "octo", name = "FACTORY_LANES_ENABLED", value = "false" }, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    /// <summary>Records every path it is asked for and answers from a queue; an empty queue fails the read.</summary>
    private sealed class SpyReader : IGhApiReader
    {
        public List<string> Paths { get; } = [];

        public Queue<Result<JsonNode, GhApiFailure>> Answers { get; } = new();

        public Task<Result<JsonNode, GhApiFailure>> GetAsync(string path, CancellationToken cancellationToken)
        {
            Paths.Add(path);
            return Task.FromResult(Answers.TryDequeue(out Result<JsonNode, GhApiFailure> answer)
                ? answer
                : Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("no answer scripted", RateLimited: false)));
        }
    }

    /// <summary>Records every write it is handed, the visibility as its kind and joined ids, and gives the one scripted answer.</summary>
    private sealed class SpyWriter : IGhVariableWriter
    {
        public List<(string Organization, string Name, string Value, string Visibility, string Ids)> Calls { get; } = [];

        /// <summary>Whether each write's token could have been cancelled.</summary>
        public List<bool> Cancellable { get; } = [];

        public Result<Unit, GhApiFailure> Answer { get; set; } = Result<Unit, GhApiFailure>.Success(Unit.Value);

        public Task<Result<Unit, GhApiFailure>> SetOrganizationVariableAsync(string organization, string name, string value, VariableVisibility visibility, CancellationToken cancellationToken)
        {
            Calls.Add((organization, name, value, visibility.Kind, string.Join(',', visibility.SelectedRepositoryIds)));
            Cancellable.Add(cancellationToken.CanBeCanceled);
            return Task.FromResult(Answer);
        }
    }
}
