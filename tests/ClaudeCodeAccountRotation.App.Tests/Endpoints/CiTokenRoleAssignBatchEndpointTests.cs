using System.Net;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

/// <summary>
/// Assign roles: several rows, each one account's stored halves for one role,
/// checked in full before any write and then sent in order with one call.
/// </summary>
public sealed partial class CiTokenRoleEndpointTests
{
    private static readonly string _previousToken = SetupTokenScript.FakeToken('Q', 60);

    private static readonly Uri _batch = new("/api/assign", UriKind.Relative);

    private static object Row(string account, string prefix, string halves) =>
        new { account, role = new { prefix, organization = "octo" }, halves };

    private static Task<HttpResponseMessage> AssignBatchAsync(HttpClient client, object body) =>
        client.PostAsJsonAsync(_batch, body, TestContext.Current.CancellationToken);

    /// <summary>The started account with its token pasted, and <see cref="Previous"/> on the roster with its own token, when asked.</summary>
    private static async Task<(AppFactory Factory, PathReader Reader)> TwoAccountsAsync(bool withKey, bool previousHasToken)
    {
        (AppFactory factory, PathReader reader) = await StartAsync(withKey, TestContext.Current.CancellationToken);
        await SeedAsync(factory, new RosterEntry(Parse(Previous)));
        using HttpClient client = factory.CreateMutatingClient();
        using (HttpResponseMessage pasted = await PasteTokenAsync(client, _pastedToken))
        {
            pasted.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        if (previousHasToken)
        {
            using HttpResponseMessage pasted = await client.PutAsJsonAsync(Account(Previous, "/ci-token-value"), new { token = _previousToken }, TestContext.Current.CancellationToken);
            pasted.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        AnswerAll(reader, "PR_UNBLOCK_CLAUDE_CODE_OAUTH_TOKEN", "PR_UNBLOCK_CLAUDE_API_KEY", "PR_VERIFY_CLAUDE_CODE_OAUTH_TOKEN", "PR_VERIFY_CLAUDE_API_KEY");
        return (factory, reader);
    }

    [Fact]
    public async Task ABatchSendsEveryRowInOrderAndRecordsEachOnTheRoster()
    {
        (AppFactory factory, _) = await TwoAccountsAsync(withKey: true, previousHasToken: true);
        await using AppFactory host = factory;
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage assigned = await AssignBatchAsync(client, new
        {
            rows = new[] { Row(Email, "PR_UNBLOCK", "both"), Row(Previous, "PR_VERIFY", "token") },
            costSettings = new JsonObject { [Email] = BothOff() },
        });
        string body = await assigned.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        assigned.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        factory.Secrets.Sets.Select(static set => (set.Secret.Name, set.Value)).ShouldBe(
        [
            ("PR_UNBLOCK_CLAUDE_CODE_OAUTH_TOKEN", _pastedToken),
            ("PR_UNBLOCK_CLAUDE_API_KEY", PlantedKey),
            ("PR_VERIFY_CLAUDE_CODE_OAUTH_TOKEN", _previousToken),
        ]);
        JsonNode answer = JsonNode.Parse(body)!;
        answer["failed"]!.GetValue<int>().ShouldBe(0);
        answer["rows"]!.AsArray().Select(static row => (row!["account"]!.GetValue<string>(), row["failed"]!.GetValue<int>())).ShouldBe([(Email, 0), (Previous, 0)]);
        body.ShouldNotContain(_pastedToken);
        body.ShouldNotContain(_previousToken);
        body.ShouldNotContain(PlantedKey);
        Roster roster = await RosterAsync(factory);
        roster.Find(Parse(Email))!.CiRoles.Single().ShouldSatisfyAllConditions(
            held => held.Role.ShouldBe(_prUnblock),
            held => held.HasKey.ShouldBeTrue());
        roster.Find(Parse(Previous))!.CiRoles.Single().Role.ShouldBe(_prVerify);
        (await HistoryAsync(factory)).Select(static line => (line.Role.Prefix, line.Half, line.Account, line.Via)).ShouldBe(
        [
            ("PR_UNBLOCK", LaneHistoryEntry.TokenHalf, Email, LaneVia.Assign),
            ("PR_UNBLOCK", LaneHistoryEntry.KeyHalf, Email, LaneVia.Assign),
            ("PR_VERIFY", LaneHistoryEntry.TokenHalf, Previous, LaneVia.Assign),
        ]);
    }

    [Fact]
    public async Task ARefusalInTheLastRowSendsNothingForAnyRow()
    {
        (AppFactory factory, _) = await TwoAccountsAsync(withKey: false, previousHasToken: false);
        await using AppFactory host = factory;
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage assigned = await AssignBatchAsync(client, new
        {
            rows = new[] { Row(Email, "PR_UNBLOCK", "token"), Row(Previous, "PR_VERIFY", "token") },
        });

        assigned.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await assigned.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["refusal"]!.GetValue<string>().ShouldBe("NoStoredToken");
        factory.Secrets.Sets.ShouldBeEmpty();
        (await RosterAsync(factory)).Find(Parse(Email))!.CiRoles.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARateLimitOnAnEarlyWriteLeavesEveryLaterRowNotSent()
    {
        (AppFactory factory, _) = await TwoAccountsAsync(withKey: false, previousHasToken: true);
        await using AppFactory host = factory;
        factory.Secrets.SetErrorFor = static secret => secret.Name == "PR_UNBLOCK_CLAUDE_CODE_OAUTH_TOKEN" ? GhSecretWriter.RateLimitMessage : null;
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage assigned = await AssignBatchAsync(client, new
        {
            rows = new[] { Row(Email, "PR_UNBLOCK", "token"), Row(Previous, "PR_VERIFY", "token") },
        });
        string body = await assigned.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        assigned.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        factory.Secrets.Sets.Select(static set => set.Secret.Name).ShouldBe(["PR_UNBLOCK_CLAUDE_CODE_OAUTH_TOKEN"]);
        JsonNode answer = JsonNode.Parse(body)!;
        answer["failed"]!.GetValue<int>().ShouldBe(2);
        answer["rows"]![1]!["message"]!.GetValue<string>().ShouldContain("not sent");
        (await RosterAsync(factory)).Find(Parse(Previous))!.CiRoles.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheSameRoleTwiceIsRefusedAndNothingIsSent()
    {
        (AppFactory factory, _) = await TwoAccountsAsync(withKey: false, previousHasToken: true);
        await using AppFactory host = factory;
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage assigned = await AssignBatchAsync(client, new
        {
            rows = new[] { Row(Email, "PR_UNBLOCK", "token"), Row(Previous, "PR_UNBLOCK", "token") },
        });

        assigned.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        factory.Secrets.Sets.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnEmptyBatchIsRefused()
    {
        (AppFactory factory, _) = await TwoAccountsAsync(withKey: false, previousHasToken: false);
        await using AppFactory host = factory;
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage assigned = await AssignBatchAsync(client, new { rows = Array.Empty<object>() });

        assigned.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task TheCostGateRefusesAKeyRowWhoseAccountHasNoBothOffAnswer()
    {
        (AppFactory factory, _) = await TwoAccountsAsync(withKey: true, previousHasToken: true);
        await using AppFactory host = factory;
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage assigned = await AssignBatchAsync(client, new
        {
            rows = new[] { Row(Previous, "PR_VERIFY", "token"), Row(Email, "PR_UNBLOCK", "key") },
            costSettings = new JsonObject { [Previous] = BothOff() },
        });

        assigned.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await assigned.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["refusal"]!.GetValue<string>().ShouldBe(CostGate.Unconfirmed);
        factory.Secrets.Sets.ShouldBeEmpty();
    }

    [Fact(SkipUnless = nameof(OnUnix), Skip = "A read-only directory mode is the Unix way to refuse the roster's write")]
    [UnsupportedOSPlatform("windows")]
    public async Task ARowTheRosterCannotRecordLeavesEveryLaterRowNotSent()
    {
        (AppFactory factory, _) = await TwoAccountsAsync(withKey: false, previousHasToken: true);
        await using AppFactory host = factory;
        UnixFileMode mode = File.GetUnixFileMode(factory.AppData);
        factory.Secrets.SetErrorFor = _ =>
        {
            File.SetUnixFileMode(factory.AppData, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            return null;
        };
        using HttpClient client = factory.CreateMutatingClient();

        string body;
        try
        {
            using HttpResponseMessage assigned = await AssignBatchAsync(client, new
            {
                rows = new[] { Row(Email, "PR_UNBLOCK", "token"), Row(Previous, "PR_VERIFY", "token") },
            });
            assigned.StatusCode.ShouldBe(HttpStatusCode.OK);
            body = await assigned.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            File.SetUnixFileMode(factory.AppData, mode);
        }

        factory.Secrets.Sets.Select(static set => set.Secret.Name).ShouldBe(["PR_UNBLOCK_CLAUDE_CODE_OAUTH_TOKEN"]);
        JsonNode answer = JsonNode.Parse(body)!;
        answer["rows"]!.AsArray().Select(static row => row!["failed"]!.GetValue<int>()).ShouldBe([1, 1]);
        answer["failed"]!.GetValue<int>().ShouldBe(2);
        answer["rows"]![1]!["message"]!.GetValue<string>().ShouldContain("not sent, because the roster could not record an earlier row");
        (await RosterAsync(factory)).Find(Parse(Previous))!.CiRoles.ShouldBeEmpty();
    }

    [Fact]
    public async Task TwoKeyRowsForOneAccountPassTheCostGateOnce()
    {
        AppFactory factory = new();
        await using AppFactory host = factory;
        PathReader reader = new();
        HookedReader hooked = new(reader);
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(hooked));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new KeyStore()));
        };
        using HttpClient client = factory.CreateMutatingClient();
        using (HttpResponseMessage added = await client.PostAsJsonAsync(new Uri("/api/accounts", UriKind.Relative), new { email = Email, browser = "edge", browserProfileDirectory = "Profile 2" }, TestContext.Current.CancellationToken))
        {
            added.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using (HttpResponseMessage stored = await client.PutAsJsonAsync(Account(Email, "/api-key"), new { key = PlantedKey }, TestContext.Current.CancellationToken))
        {
            stored.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        AnswerAll(reader, "PR_UNBLOCK_CLAUDE_API_KEY", "PR_VERIFY_CLAUDE_API_KEY");
        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        hooked.OnRead = path =>
        {
            if (path == "orgs/octo/actions/secrets/PR_UNBLOCK_CLAUDE_API_KEY")
            {
                rosterFile.UpdateAsync(roster => roster.With(roster.Find(Parse(Email))! with { CostSettingsConfirmedOn = null }), CancellationToken.None).GetAwaiter().GetResult();
            }
        };

        using HttpResponseMessage assigned = await AssignBatchAsync(client, new
        {
            rows = new[] { Row(Email, "PR_UNBLOCK", "key"), Row(Email, "PR_VERIFY", "key") },
            costSettings = new JsonObject { [Email] = BothOff() },
        });

        assigned.StatusCode.ShouldBe(HttpStatusCode.OK, await assigned.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        factory.Secrets.Sets.Select(static set => set.Secret.Name).ShouldBe(["PR_UNBLOCK_CLAUDE_API_KEY", "PR_VERIFY_CLAUDE_API_KEY"]);
        (await RosterAsync(factory)).Find(Parse(Email))!.CostSettingsConfirmedOn.ShouldBeNull("the date cleared after the first row's gate stays cleared only when the second row runs no gate");
    }

    [Fact]
    public async Task TheKeyCreditResetRunsOnceForTheKeySecretsOfEveryRow()
    {
        (AppFactory factory, PathReader reader) = await StartAsync(withKey: true, TestContext.Current.CancellationToken);
        await using AppFactory host = factory;
        AnswerAll(reader, "PR_UNBLOCK_CLAUDE_API_KEY", "PR_VERIFY_CLAUDE_API_KEY");
        reader.Answers["orgs/tako/actions/secrets/TAKO_LANE_CLAUDE_API_KEY"] = PathReader.Secret("TAKO_LANE_CLAUDE_API_KEY", "all");
        reader.Answers[ResetPath] = ResetVariable("all");
        reader.Answers["orgs/tako/actions/variables/" + KeyCreditReset.Name] = ResetVariable("private");
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage assigned = await AssignBatchAsync(client, new
        {
            rows = new[]
            {
                Row(Email, "PR_UNBLOCK", "key"),
                Row(Email, "PR_VERIFY", "key"),
                new { account = Email, role = new { prefix = "TAKO_LANE", organization = "tako" }, halves = "key" },
            },
            costSettings = new JsonObject { [Email] = BothOff() },
        });

        assigned.StatusCode.ShouldBe(HttpStatusCode.OK, await assigned.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        factory.Secrets.Sets.Count.ShouldBe(3);
        factory.Variables.Calls.ShouldBe(
        [
            ("octo", KeyCreditReset.Name, "2026-09-07T12:00:00Z", "all"),
            ("tako", KeyCreditReset.Name, "2026-09-07T12:00:00Z", "private"),
        ]);
    }

    [Fact]
    public async Task ARowWithNoAccountOrThatIsNotAnObjectIsRefused()
    {
        (AppFactory factory, _) = await TwoAccountsAsync(withKey: false, previousHasToken: true);
        await using AppFactory host = factory;
        using HttpClient client = factory.CreateMutatingClient();
        (object Rows, string Error)[] cases =
        [
            (new object[] { Row(Email, "PR_UNBLOCK", "token"), new { role = new { prefix = "PR_VERIFY", organization = "octo" }, halves = "token" } }, "each row names its account"),
            (new object[] { Row(Email, "PR_UNBLOCK", "token"), "PR_VERIFY" }, "each row is { account, role, halves }"),
        ];

        foreach ((object rows, string error) in cases)
        {
            using HttpResponseMessage assigned = await AssignBatchAsync(client, new { rows });

            assigned.StatusCode.ShouldBe(HttpStatusCode.BadRequest, error);
            (await assigned.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["error"]!.GetValue<string>().ShouldBe(error);
        }

        factory.Secrets.Sets.ShouldBeEmpty();
    }

    /// <summary>A <see cref="PathReader"/> that runs <see cref="OnRead"/> on each path before answering it.</summary>
    private sealed class HookedReader(PathReader inner) : IGhApiReader
    {
        public Action<string>? OnRead { get; set; }

        public Task<Result<JsonNode, GhApiFailure>> GetAsync(string path, CancellationToken cancellationToken)
        {
            OnRead?.Invoke(path);
            return inner.GetAsync(path, cancellationToken);
        }
    }
}
