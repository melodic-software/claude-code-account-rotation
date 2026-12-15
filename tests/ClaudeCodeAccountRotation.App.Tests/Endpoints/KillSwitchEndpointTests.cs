using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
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

    private static List<(string Name, string Owner, string? State, bool Writable, string? ToggleValue, string? LegacyAliasFor, bool Inverted)> Switches(JsonObject body) =>
        [.. body["killSwitches"]!.AsArray().Select(static item => (
            item!["name"]!.GetValue<string>(),
            item["owner"]!.GetValue<string>(),
            item["state"]?.GetValue<string>(),
            item["writable"]!.GetValue<bool>(),
            item["toggleValue"]?.GetValue<string>(),
            item["legacyAliasFor"]?.GetValue<string>(),
            item["inverted"]?.GetValue<bool>() ?? false))];

    [Fact]
    public async Task TheCheckReadsTheOrganizationSwitchesAndEachLaneRepositorySwitch()
    {
        (AppFactory factory, SpyReader reader, SpyWriter writer) = await StartAsync("octo/lanes", "octo/other");
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();
        await HoldAsync(factory);
        reader.FallbackToNotFound = true;
        reader.ByPath["orgs/octo/actions/secrets?per_page=100&page=1"] = Result<JsonNode, GhApiFailure>.Success(SecretsPage());
        reader.ByPath["orgs/octo/actions/variables/AUTOMATION_LANES_ENABLED"] = Variable("AUTOMATION_LANES_ENABLED", "true");
        reader.ByPath["orgs/octo/actions/variables/METERED_API_KEYS_ENABLED"] = Variable("METERED_API_KEYS_ENABLED", "false");
        reader.ByPath["orgs/octo/actions/variables/PR_REVIEW_DISABLED"] = Variable("PR_REVIEW_DISABLED", "true");
        reader.ByPath["orgs/octo/actions/variables/ANTHROPIC_PROVIDER_DISABLED"] = Variable("ANTHROPIC_PROVIDER_DISABLED", "false");
        reader.ByPath["orgs/octo/actions/variables/FACTORY_LANES_ENABLED"] = Variable("FACTORY_LANES_ENABLED", "true");
        reader.ByPath["orgs/octo/actions/variables/CLAUDE_API_KEYS_DISABLED"] = Variable("CLAUDE_API_KEYS_DISABLED", "true");
        reader.ByPath["repos/octo/lanes/actions/variables/AUTOMATION_LANES_REPO_ENABLED"] = Variable("AUTOMATION_LANES_REPO_ENABLED", "true");
        reader.ByPath["repos/octo/lanes/actions/variables/LOCAL_CODEX_RUNNER_ENABLED"] = Variable("LOCAL_CODEX_RUNNER_ENABLED", "true");
        reader.ByPath["repos/octo/lanes/actions/variables/OPENAI_PROVIDER_DISABLED"] = Variable("OPENAI_PROVIDER_DISABLED", "true");
        reader.ByPath["repos/octo/lanes/actions/variables/FACTORY_LANES_REPO_ENABLED"] = Variable("FACTORY_LANES_REPO_ENABLED", "true");

        using HttpResponseMessage response = await client.PostAsJsonAsync(_check, new { }, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        reader.Paths.ShouldBe([
            "orgs/octo/actions/secrets?per_page=100&page=1",
            .. KillSwitches.ForScope(KillSwitchScope.Organization).Select(static kill => kill.PathIn("octo")),
            .. KillSwitches.ForScope(KillSwitchScope.Repository).Select(static kill => kill.PathIn("octo/lanes")),
            .. KillSwitches.ForScope(KillSwitchScope.Repository).Select(static kill => kill.PathIn("octo/other")),
        ]);
        Switches((await response.Content.ReadFromJsonAsync<JsonObject>(Token))!).ShouldBe([
            ("AUTOMATION_LANES_ENABLED", "octo", "running", true, "false", null, false),
            ("METERED_API_KEYS_ENABLED", "octo", "stopped", true, "true", null, false),
            ("PR_REVIEW_DISABLED", "octo", "stopped", true, "false", null, false),
            ("SECURITY_REVIEW_DISABLED", "octo", "running", true, null, null, false),
            ("ANTHROPIC_PROVIDER_DISABLED", "octo", "running", true, "true", null, false),
            ("OPENAI_PROVIDER_DISABLED", "octo", "running", true, null, null, false),
            ("GOOGLE_PROVIDER_DISABLED", "octo", "running", true, null, null, false),
            ("FACTORY_LANES_ENABLED", "octo", "running", true, "false", "AUTOMATION_LANES_ENABLED", false),
            ("CLAUDE_API_KEYS_DISABLED", "octo", "stopped", true, "false", "METERED_API_KEYS_ENABLED", true),
            ("AUTOMATION_LANES_REPO_ENABLED", "octo/lanes", "running", false, null, null, false),
            ("LOCAL_CODEX_RUNNER_ENABLED", "octo/lanes", "running", false, null, null, false),
            ("LOCAL_GEMINI_RUNNER_ENABLED", "octo/lanes", "stopped", false, null, null, false),
            ("PR_REVIEW_DISABLED", "octo/lanes", "running", false, null, null, false),
            ("SECURITY_REVIEW_DISABLED", "octo/lanes", "running", false, null, null, false),
            ("ANTHROPIC_PROVIDER_DISABLED", "octo/lanes", "running", false, null, null, false),
            ("OPENAI_PROVIDER_DISABLED", "octo/lanes", "stopped", false, null, null, false),
            ("GOOGLE_PROVIDER_DISABLED", "octo/lanes", "running", false, null, null, false),
            ("FACTORY_LANES_REPO_ENABLED", "octo/lanes", "running", false, null, "AUTOMATION_LANES_REPO_ENABLED", false),
            ("AUTOMATION_LANES_REPO_ENABLED", "octo/other", "not set", false, null, null, false),
            ("LOCAL_CODEX_RUNNER_ENABLED", "octo/other", "stopped", false, null, null, false),
            ("LOCAL_GEMINI_RUNNER_ENABLED", "octo/other", "stopped", false, null, null, false),
            ("PR_REVIEW_DISABLED", "octo/other", "running", false, null, null, false),
            ("SECURITY_REVIEW_DISABLED", "octo/other", "running", false, null, null, false),
            ("ANTHROPIC_PROVIDER_DISABLED", "octo/other", "running", false, null, null, false),
            ("OPENAI_PROVIDER_DISABLED", "octo/other", "running", false, null, null, false),
            ("GOOGLE_PROVIDER_DISABLED", "octo/other", "running", false, null, null, false),
            ("FACTORY_LANES_REPO_ENABLED", "octo/other", "not set", false, null, "AUTOMATION_LANES_REPO_ENABLED", false),
        ]);
        writer.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("True")]
    [InlineData("False")]
    [InlineData(" true")]
    [InlineData(" false")]
    [InlineData("1")]
    public async Task AnOrganizationSwitchWithAnUnexpectedValueOffersOnlyItsStopValue(string value)
    {
        (string Name, string StopValue)[] stops =
        [
            ("AUTOMATION_LANES_ENABLED", "false"),
            ("METERED_API_KEYS_ENABLED", "false"),
            ("PR_REVIEW_DISABLED", "true"),
            ("SECURITY_REVIEW_DISABLED", "true"),
            ("ANTHROPIC_PROVIDER_DISABLED", "true"),
            ("OPENAI_PROVIDER_DISABLED", "true"),
            ("GOOGLE_PROVIDER_DISABLED", "true"),
            ("FACTORY_LANES_ENABLED", "false"),
            ("CLAUDE_API_KEYS_DISABLED", "true"),
            ("FACTORY_REVIEW_DISABLED", "true"),
            ("FACTORY_SECURITY_REVIEW_DISABLED", "true"),
            ("CLAUDE_PROVIDER_DISABLED", "true"),
            ("CODEX_PROVIDER_DISABLED", "true"),
            ("GEMINI_PROVIDER_DISABLED", "true"),
        ];
        (AppFactory factory, SpyReader reader, SpyWriter writer) = await StartAsync();
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();
        await HoldAsync(factory);
        reader.ByPath["orgs/octo/actions/secrets?per_page=100&page=1"] = Result<JsonNode, GhApiFailure>.Success(SecretsPage());
        foreach ((string name, string _) in stops)
        {
            reader.ByPath["orgs/octo/actions/variables/" + name] = Variable(name, value);
        }

        using HttpResponseMessage response = await client.PostAsJsonAsync(_check, new { }, Token);

        Switches((await response.Content.ReadFromJsonAsync<JsonObject>(Token))!)
            .Select(static item => (item.Name, item.State, item.ToggleValue))
            .ShouldBe(stops.Select(static stop => (stop.Name, (string?)"unexpected value", (string?)stop.StopValue)), ignoreOrder: true);
        writer.Calls.ShouldBeEmpty();

        foreach ((string name, string stopValue) in stops)
        {
            reader.ByPath["orgs/octo/actions/variables/" + name] = Variable(name, stopValue);
            using HttpResponseMessage stopped = await client.PostAsJsonAsync(_toggle, new { org = "octo", name, value = stopValue }, Token);
            stopped.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await stopped.Content.ReadFromJsonAsync<JsonObject>(Token))!["state"]!.GetValue<string>().ShouldBe("stopped");
        }

        writer.Calls.Select(static call => (call.Name, call.Value)).ShouldBe(stops);
    }

    [Fact]
    public async Task ASwitchThatCannotBeReadSaysWhyAndShowsNoState()
    {
        (AppFactory factory, SpyReader reader, SpyWriter writer) = await StartAsync();
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();
        await HoldAsync(factory);
        reader.FallbackToNotFound = true;
        reader.ByPath["orgs/octo/actions/secrets?per_page=100&page=1"] = Result<JsonNode, GhApiFailure>.Success(SecretsPage());
        reader.ByPath["orgs/octo/actions/variables/AUTOMATION_LANES_ENABLED"] = Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("GitHub answered HTTP 403", RateLimited: false, 403));

        using HttpResponseMessage response = await client.PostAsJsonAsync(_check, new { }, Token);

        JsonObject lanes = (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!["killSwitches"]![0]!.AsObject();
        lanes["name"]!.GetValue<string>().ShouldBe("AUTOMATION_LANES_ENABLED");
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
    [InlineData("AUTOMATION_LANES_ENABLED", ConfigurationSwitchScope.Organization, "true", true, "false")]
    [InlineData("AUTOMATION_LANES_ENABLED", ConfigurationSwitchScope.Organization, "false", false, "true")]
    [InlineData("AUTOMATION_LANES_ENABLED", ConfigurationSwitchScope.Organization, null, false, null)]
    [InlineData("METERED_API_KEYS_ENABLED", ConfigurationSwitchScope.Organization, "true", true, "false")]
    [InlineData("METERED_API_KEYS_ENABLED", ConfigurationSwitchScope.Organization, "false", false, "true")]
    [InlineData("METERED_API_KEYS_ENABLED", ConfigurationSwitchScope.Organization, null, false, null)]
    [InlineData("PR_REVIEW_DISABLED", ConfigurationSwitchScope.Organization, "false", true, "true")]
    [InlineData("PR_REVIEW_DISABLED", ConfigurationSwitchScope.Organization, "true", false, "false")]
    [InlineData("PR_REVIEW_DISABLED", ConfigurationSwitchScope.Organization, null, true, null)]
    [InlineData("SECURITY_REVIEW_DISABLED", ConfigurationSwitchScope.Organization, "false", true, "true")]
    [InlineData("SECURITY_REVIEW_DISABLED", ConfigurationSwitchScope.Organization, "true", false, "false")]
    [InlineData("OPENAI_PROVIDER_DISABLED", ConfigurationSwitchScope.Repository, "true", false, null)]
    [InlineData("ANTHROPIC_PROVIDER_DISABLED", ConfigurationSwitchScope.Organization, "false", true, "true")]
    [InlineData("ANTHROPIC_PROVIDER_DISABLED", ConfigurationSwitchScope.Organization, "true", false, "false")]
    [InlineData("AUTOMATION_LANES_REPO_ENABLED", ConfigurationSwitchScope.Repository, "true", true, null)]
    [InlineData("AUTOMATION_LANES_REPO_ENABLED", ConfigurationSwitchScope.Repository, "false", false, null)]
    [InlineData("LOCAL_CODEX_RUNNER_ENABLED", ConfigurationSwitchScope.Repository, "true", true, null)]
    [InlineData("LOCAL_GEMINI_RUNNER_ENABLED", ConfigurationSwitchScope.Repository, "false", false, null)]
    [InlineData("LOCAL_GEMINI_RUNNER_ENABLED", ConfigurationSwitchScope.Repository, null, false, null)]
    [InlineData("FACTORY_LANES_ENABLED", ConfigurationSwitchScope.Organization, "true", true, "false")]
    [InlineData("FACTORY_LANES_ENABLED", ConfigurationSwitchScope.Organization, "false", false, "true")]
    [InlineData("FACTORY_LANES_ENABLED", ConfigurationSwitchScope.Organization, null, false, null)]
    [InlineData("CLAUDE_API_KEYS_DISABLED", ConfigurationSwitchScope.Organization, "false", true, "true")]
    [InlineData("CLAUDE_API_KEYS_DISABLED", ConfigurationSwitchScope.Organization, "true", false, "false")]
    [InlineData("CLAUDE_API_KEYS_DISABLED", ConfigurationSwitchScope.Organization, null, true, null)]
    [InlineData("FACTORY_REVIEW_DISABLED", ConfigurationSwitchScope.Organization, "false", true, "true")]
    [InlineData("FACTORY_REVIEW_DISABLED", ConfigurationSwitchScope.Organization, "true", false, "false")]
    [InlineData("FACTORY_REVIEW_DISABLED", ConfigurationSwitchScope.Organization, null, true, null)]
    [InlineData("FACTORY_SECURITY_REVIEW_DISABLED", ConfigurationSwitchScope.Organization, "false", true, "true")]
    [InlineData("FACTORY_SECURITY_REVIEW_DISABLED", ConfigurationSwitchScope.Organization, "true", false, "false")]
    [InlineData("FACTORY_SECURITY_REVIEW_DISABLED", ConfigurationSwitchScope.Organization, null, true, null)]
    [InlineData("FACTORY_LANES_REPO_ENABLED", ConfigurationSwitchScope.Repository, "true", true, null)]
    [InlineData("FACTORY_LANES_REPO_ENABLED", ConfigurationSwitchScope.Repository, "false", false, null)]
    public async Task EachSwitchReadsRunningOrStoppedByItsOwnRule(string name, ConfigurationSwitchScope scope, string? value, bool running, string? expectedToggleValue)
    {
        KillSwitchScope internalScope = scope == ConfigurationSwitchScope.Organization ? KillSwitchScope.Organization : KillSwitchScope.Repository;
        KillSwitch kill = KillSwitches.All.Single(candidate => candidate.Name == name && candidate.Scope == internalScope);
        SpyReader reader = new();
        reader.Answers.Enqueue(value is null ? NotFound() : Variable(name, value));
        string owner = internalScope == KillSwitchScope.Organization ? "octo" : "octo/lanes";

        var view = KillSwitchView.Of(kill, owner, await reader.GetVariableAsync(kill.PathIn(owner), Token));

        view.State.ShouldBe(running ? "running" : "stopped");
        view.Exists.ShouldBe(value is not null);
        view.ToggleValue.ShouldBe(expectedToggleValue);
    }

    [Theory]
    [InlineData("AUTOMATION_LANES_REPO_ENABLED", null, "not set")]
    [InlineData("AUTOMATION_LANES_REPO_ENABLED", "true", "running")]
    [InlineData("AUTOMATION_LANES_REPO_ENABLED", "false", "stopped")]
    [InlineData("AUTOMATION_LANES_REPO_ENABLED", "", "unexpected value")]
    [InlineData("AUTOMATION_LANES_REPO_ENABLED", "True", "unexpected value")]
    [InlineData("AUTOMATION_LANES_REPO_ENABLED", "1", "unexpected value")]
    [InlineData("FACTORY_LANES_REPO_ENABLED", null, "not set")]
    [InlineData("FACTORY_LANES_REPO_ENABLED", "true", "running")]
    [InlineData("FACTORY_LANES_REPO_ENABLED", "false", "stopped")]
    [InlineData("FACTORY_LANES_REPO_ENABLED", "", "unexpected value")]
    [InlineData("FACTORY_LANES_REPO_ENABLED", "True", "unexpected value")]
    [InlineData("FACTORY_LANES_REPO_ENABLED", " true", "unexpected value")]
    [InlineData("FACTORY_LANES_REPO_ENABLED", "1", "unexpected value")]
    [InlineData("LOCAL_CODEX_RUNNER_ENABLED", "True", "unexpected value")]
    [InlineData("PR_REVIEW_DISABLED", "True", "unexpected value")]
    public async Task TheCheckAnswersWithEachRepositorySwitchState(string name, string? value, string state)
    {
        (AppFactory factory, SpyReader reader, SpyWriter writer) = await StartAsync("octo/lanes");
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();
        await HoldAsync(factory);
        reader.FallbackToNotFound = true;
        reader.ByPath["orgs/octo/actions/secrets?per_page=100&page=1"] = Result<JsonNode, GhApiFailure>.Success(SecretsPage());
        if (value is not null)
        {
            reader.ByPath["repos/octo/lanes/actions/variables/" + name] = Variable(name, value);
        }

        using HttpResponseMessage response = await client.PostAsJsonAsync(_check, new { }, Token);

        JsonObject row = (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!["killSwitches"]!.AsArray()
            .Single(item => item!["owner"]!.GetValue<string>() == "octo/lanes" && item["name"]!.GetValue<string>() == name)!.AsObject();
        row["state"]!.GetValue<string>().ShouldBe(state);
        row["exists"]!.GetValue<bool>().ShouldBe(value is not null);
        (row["value"]?.GetValue<string>()).ShouldBe(value);
        row["toggleValue"].ShouldBeNull();
        row["error"].ShouldBeNull();
        writer.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("AUTOMATION_LANES_REPO_ENABLED")]
    [InlineData("LOCAL_CODEX_RUNNER_ENABLED")]
    [InlineData("LOCAL_GEMINI_RUNNER_ENABLED")]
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

    [Fact]
    public async Task TogglingCanonicalMeteredApiKeysClearsAutoDisabledStateOnlyWhenCombinedStateRuns()
    {
        (AppFactory factory, SpyReader reader, SpyWriter writer) = await StartAsync();
        await using AppFactory _ = factory;
        ApiKeyAutoRotationStateFile autoState = factory.Services.GetRequiredService<ApiKeyAutoRotationStateFile>();
        await autoState.UpdateAsync(
            snapshot => snapshot.WithAutoDisabled("octo", ["METERED_API_KEYS_ENABLED", "CLAUDE_API_KEYS_DISABLED"]),
            Token);

        using HttpClient client = factory.CreateMutatingClient();
        reader.FallbackToNotFound = true;
        reader.Answers.Enqueue(Variable("METERED_API_KEYS_ENABLED", "false", "private"));
        reader.ByPath["orgs/octo/actions/variables/METERED_API_KEYS_ENABLED"] = Variable("METERED_API_KEYS_ENABLED", "true", "private");
        reader.ByPath["orgs/octo/actions/variables/CLAUDE_API_KEYS_DISABLED"] = Variable("CLAUDE_API_KEYS_DISABLED", "true", "private");

        using HttpResponseMessage partial = await client.PostAsJsonAsync(_toggle, new { org = "octo", name = "METERED_API_KEYS_ENABLED", value = "true" }, Token);

        partial.StatusCode.ShouldBe(HttpStatusCode.OK);
        writer.Calls.ShouldBe([("octo", "METERED_API_KEYS_ENABLED", "true", "private", "")]);
        autoState.Snapshot.IsAutoDisabled("octo").ShouldBeTrue();
        autoState.Snapshot.ManagedVariablesFor("octo").ShouldBe(["CLAUDE_API_KEYS_DISABLED"]);

        reader.Answers.Enqueue(Variable("CLAUDE_API_KEYS_DISABLED", "true", "private"));
        reader.ByPath["orgs/octo/actions/variables/CLAUDE_API_KEYS_DISABLED"] = Variable("CLAUDE_API_KEYS_DISABLED", "false", "private");

        using HttpResponseMessage finished = await client.PostAsJsonAsync(_toggle, new { org = "octo", name = "CLAUDE_API_KEYS_DISABLED", value = "false" }, Token);

        finished.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await finished.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        body["state"]!.GetValue<string>().ShouldBe("running");
        body["toggleValue"]!.GetValue<string>().ShouldBe("true");
        autoState.Snapshot.IsAutoDisabled("octo").ShouldBeFalse();
    }

    /// <summary>Records every path it is asked for and answers by path or from a queue.</summary>
    private sealed class SpyReader : IGhApiReader
    {
        public List<string> Paths { get; } = [];

        public Dictionary<string, Result<JsonNode, GhApiFailure>> ByPath { get; } = new(StringComparer.Ordinal);

        public Queue<Result<JsonNode, GhApiFailure>> Answers { get; } = new();

        public bool FallbackToNotFound { get; set; }

        public Task<Result<JsonNode, GhApiFailure>> GetAsync(string path, CancellationToken cancellationToken)
        {
            Paths.Add(path);
            if (ByPath.TryGetValue(path, out Result<JsonNode, GhApiFailure> mapped))
            {
                return Task.FromResult(mapped);
            }

            if (Answers.TryDequeue(out Result<JsonNode, GhApiFailure> answer))
            {
                return Task.FromResult(answer);
            }

            return Task.FromResult(FallbackToNotFound
                ? NotFound()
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
