using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Switching;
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

    private static readonly Uri _stopAll = new("/api/stop", UriKind.Relative);

    private static object Row(string account, string prefix, string halves) =>
        new { account, role = new { prefix, organization = "octo" }, halves };

    private static Task<HttpResponseMessage> AssignBatchAsync(HttpClient client, object body) =>
        client.PostAsJsonAsync(_batch, body, TestContext.Current.CancellationToken);

    private static Uri Job(string id) => new("/api/assign/" + Uri.EscapeDataString(id), UriKind.Relative);

    /// <summary>Posts the batch, asserts the 202 with every row pending, and returns the job's id and the raw body.</summary>
    private static async Task<(string Id, string Body)> AcceptedAsync(HttpClient client, object body)
    {
        using HttpResponseMessage assigned = await AssignBatchAsync(client, body);
        string text = await assigned.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        assigned.StatusCode.ShouldBe(HttpStatusCode.Accepted, text);
        JsonNode answer = JsonNode.Parse(text)!;
        answer["rows"]!.AsArray().ShouldAllBe(static row => row!["state"]!.GetValue<string>() == "pending" && row["message"]!.GetValue<string>() == string.Empty);
        return (answer["id"]!.GetValue<string>(), text);
    }

    /// <summary>Reads the job until it says it is done, and returns that answer.</summary>
    private static async Task<JsonNode> DoneAsync(HttpClient client, string id)
    {
        JsonNode job;
        int polls = 0;
        do
        {
            using HttpResponseMessage polled = await client.GetAsync(Job(id), TestContext.Current.CancellationToken);
            string text = await polled.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            polled.StatusCode.ShouldBe(HttpStatusCode.OK, text);
            job = JsonNode.Parse(text)!;
            if (job["done"]!.GetValue<bool>())
            {
                break;
            }

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        while (++polls < 500);

        job["done"]!.GetValue<bool>().ShouldBeTrue("the job did not finish within 10 s");
        job["id"]!.GetValue<string>().ShouldBe(id);
        return job;
    }

    private static string[] States(JsonNode job) =>
        [.. job["rows"]!.AsArray().Select(static row => row!["state"]!.GetValue<string>())];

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

        (string id, string accepted) = await AcceptedAsync(client, new
        {
            rows = new[] { Row(Email, "PR_UNBLOCK", "both"), Row(Previous, "PR_VERIFY", "token") },
            costSettings = new JsonObject { [Email] = BothOff() },
        });
        JsonNode answer = await DoneAsync(client, id);
        string body = answer.ToJsonString();

        factory.Secrets.Sets.Select(static set => (set.Secret.Name, set.Value)).ShouldBe(
        [
            ("PR_UNBLOCK_CLAUDE_CODE_OAUTH_TOKEN", _pastedToken),
            ("PR_UNBLOCK_CLAUDE_API_KEY", PlantedKey),
            ("PR_VERIFY_CLAUDE_CODE_OAUTH_TOKEN", _previousToken),
        ]);
        answer["failedRows"]!.GetValue<int>().ShouldBe(0);
        answer["rows"]!.AsArray().Select(static row => (row!["account"]!.GetValue<string>(), row["role"]!.GetValue<string>(), row["state"]!.GetValue<string>()))
            .ShouldBe([(Email, "PR_UNBLOCK in org octo", "sent"), (Previous, "PR_VERIFY in org octo", "sent")]);
        foreach (string text in new[] { accepted, body, string.Join('\n', factory.Logs.Lines) })
        {
            text.ShouldNotContain(_pastedToken);
            text.ShouldNotContain(_previousToken);
            text.ShouldNotContain(PlantedKey);
        }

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

        (string id, _) = await AcceptedAsync(client, new
        {
            rows = new[] { Row(Email, "PR_UNBLOCK", "token"), Row(Previous, "PR_VERIFY", "token") },
        });
        JsonNode answer = await DoneAsync(client, id);

        factory.Secrets.Sets.Select(static set => set.Secret.Name).ShouldBe(["PR_UNBLOCK_CLAUDE_CODE_OAUTH_TOKEN"]);
        States(answer).ShouldBe(["failed", "notSent"]);
        answer["failedRows"]!.GetValue<int>().ShouldBe(2);
        answer["rows"]![1]!["message"]!.GetValue<string>().ShouldContain("not sent, because an earlier write hit GitHub's rate limit");
        (await RosterAsync(factory)).Find(Parse(Previous))!.CiRoles.ShouldBeEmpty();
    }

    [Fact]
    public async Task ABothRowHitByARateLimitCountsAsOneFailedRowNotTwoSecrets()
    {
        (AppFactory factory, PathReader reader) = await TwoAccountsAsync(withKey: true, previousHasToken: true);
        await using AppFactory host = factory;
        factory.Secrets.SetErrorFor = static secret => secret.Name == "PR_UNBLOCK_CLAUDE_CODE_OAUTH_TOKEN" ? GhSecretWriter.RateLimitMessage : null;
        using HttpClient client = factory.CreateMutatingClient();

        (string id, _) = await AcceptedAsync(client, new
        {
            rows = new[] { Row(Email, "PR_UNBLOCK", "both"), Row(Previous, "PR_VERIFY", "token") },
            costSettings = new JsonObject { [Email] = BothOff() },
        });
        JsonNode answer = await DoneAsync(client, id);

        factory.Secrets.Sets.Select(static set => set.Secret.Name).ShouldBe(["PR_UNBLOCK_CLAUDE_CODE_OAUTH_TOKEN"]);
        States(answer).ShouldBe(["failed", "notSent"]);
        answer["failedRows"]!.GetValue<int>().ShouldBe(2, "two rows did not land, though three secrets were not set");
        reader.Paths.ShouldNotContain(ResetPath, "a started mark reads the variable before the job is done, so no read means no mark");
    }

    [Fact]
    public async Task AnUnknownJobIsNotFound()
    {
        (AppFactory factory, _) = await TwoAccountsAsync(withKey: false, previousHasToken: false);
        await using AppFactory host = factory;
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage polled = await client.GetAsync(Job("0123456789abcdef0123456789abcdef"), TestContext.Current.CancellationToken);

        polled.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AFinishedJobIsDroppedTenMinutesAfterItIsDone()
    {
        (AppFactory factory, _) = await TwoAccountsAsync(withKey: false, previousHasToken: true);
        await using AppFactory host = factory;
        using HttpClient client = factory.CreateMutatingClient();
        (string id, _) = await AcceptedAsync(client, new { rows = new[] { Row(Email, "PR_UNBLOCK", "token") } });
        await DoneAsync(client, id);

        factory.Clock.Advance(TimeSpan.FromMinutes(9));
        using (HttpResponseMessage kept = await client.GetAsync(Job(id), TestContext.Current.CancellationToken))
        {
            kept.StatusCode.ShouldBe(HttpStatusCode.OK, "nine minutes after done");
        }

        factory.Clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        using HttpResponseMessage dropped = await client.GetAsync(Job(id), TestContext.Current.CancellationToken);
        dropped.StatusCode.ShouldBe(HttpStatusCode.NotFound, "just past ten minutes after done");
    }

    [Fact]
    public async Task ShutdownIsRefusedWhileAJobIsSendingAndTheRowsShowItsProgress()
    {
        (AppFactory factory, _) = await TwoAccountsAsync(withKey: false, previousHasToken: true);
        await using AppFactory host = factory;
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim release = new();
        factory.Secrets.SetErrorFor = _ =>
        {
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(30));
            return null;
        };
        using HttpClient client = factory.CreateMutatingClient();

        string id;
        try
        {
            (id, _) = await AcceptedAsync(client, new
            {
                rows = new[] { Row(Email, "PR_UNBLOCK", "token"), Row(Previous, "PR_VERIFY", "token") },
            });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            using (HttpResponseMessage polled = await client.GetAsync(Job(id), TestContext.Current.CancellationToken))
            {
                JsonNode job = JsonNode.Parse(await polled.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
                job["done"]!.GetValue<bool>().ShouldBeFalse();
                States(job).ShouldBe(["sending", "pending"]);
            }

            using HttpResponseMessage stopped = await client.PostAsync(new Uri("/api/shutdown", UriKind.Relative), null, TestContext.Current.CancellationToken);
            stopped.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await stopped.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["error"]!.GetValue<string>().ShouldBe("an assign job is running");
        }
        finally
        {
            release.Set();
        }

        States(await DoneAsync(client, id)).ShouldBe(["sent", "sent"]);
    }

    [Fact]
    public async Task ABatchIsRefusedWhileAStopIsUnderWayAndNothingIsSent()
    {
        FakePeerRotationInstance side = new("unused");
        TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim answer = new();
        side.OnShutdown = () =>
        {
            asked.TrySetResult();
            answer.Wait(TimeSpan.FromSeconds(30));
            return Result<string, string>.Failure("a switch or import is in flight");
        };
        await using AppFactory factory = await OneAccountBesideAsync(side);
        using HttpClient client = factory.CreateMutatingClient();

        Task<HttpResponseMessage> stop = client.PostAsync(_stopAll, null, TestContext.Current.CancellationToken);
        try
        {
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            using HttpResponseMessage assigned = await AssignBatchAsync(client, new { rows = new[] { Row(Email, "PR_UNBLOCK", "token") } });

            string text = await assigned.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            assigned.StatusCode.ShouldBe(HttpStatusCode.Conflict, text);
            JsonNode.Parse(text)!["refusal"]!.GetValue<string>().ShouldBe("Stopping");
        }
        finally
        {
            answer.Set();
        }

        using HttpResponseMessage stopped = await stop;
        stopped.StatusCode.ShouldBe(HttpStatusCode.Conflict, "the side refused, so the leader keeps running");
        factory.Secrets.Sets.ShouldBeEmpty();
    }

    [Fact]
    public async Task ABatchIsAcceptedAfterAStopTheSideRefused()
    {
        FakePeerRotationInstance side = new("unused")
        {
            OnShutdown = static () => Result<string, string>.Failure("a switch or import is in flight"),
        };
        await using AppFactory factory = await OneAccountBesideAsync(side);
        using HttpClient client = factory.CreateMutatingClient();
        using (HttpResponseMessage stopped = await client.PostAsync(_stopAll, null, TestContext.Current.CancellationToken))
        {
            stopped.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        }

        (string id, _) = await AcceptedAsync(client, new { rows = new[] { Row(Email, "PR_UNBLOCK", "token") } });

        States(await DoneAsync(client, id)).ShouldBe(["sent"]);
        factory.Secrets.Sets.Select(static set => (set.Secret.Name, set.Value)).ShouldBe([("PR_UNBLOCK_CLAUDE_CODE_OAUTH_TOKEN", _pastedToken)]);
    }

    [Fact]
    public async Task WhileAJobHoldsARoleAnAssignNamingItIsRefusedAndAnotherRoleIsAccepted()
    {
        (AppFactory factory, _) = await TwoAccountsAsync(withKey: false, previousHasToken: true);
        await using AppFactory host = factory;
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim release = new();
        int held = 0;
        factory.Secrets.SetErrorFor = secret =>
        {
            if (secret.Name == "PR_UNBLOCK_CLAUDE_CODE_OAUTH_TOKEN" && Interlocked.Increment(ref held) == 1)
            {
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(30));
            }

            return null;
        };
        using HttpClient client = factory.CreateMutatingClient();

        string holding;
        string other;
        try
        {
            (holding, _) = await AcceptedAsync(client, new { rows = new[] { Row(Email, "PR_UNBLOCK", "token") } });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            using (HttpResponseMessage single = await AssignRoleAsync(client, new { prefix = "PR_UNBLOCK", organization = "octo" }, "token"))
            {
                string text = await single.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                single.StatusCode.ShouldBe(HttpStatusCode.Conflict, "Assign to role: " + text);
                JsonNode.Parse(text)!["refusal"]!.GetValue<string>().ShouldBe("RoleBusy");
            }

            using (HttpResponseMessage batch = await AssignBatchAsync(client, new { rows = new[] { Row(Previous, "PR_VERIFY", "token"), Row(Previous, "PR_UNBLOCK", "token") } }))
            {
                string text = await batch.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                batch.StatusCode.ShouldBe(HttpStatusCode.Conflict, "Assign roles: " + text);
                JsonNode.Parse(text)!["refusal"]!.GetValue<string>().ShouldBe("RoleBusy");
            }

            (other, _) = await AcceptedAsync(client, new { rows = new[] { Row(Previous, "PR_VERIFY", "token") } });
            States(await DoneAsync(client, other)).ShouldBe(["sent"], "a role no running job holds is sent while the other job waits");
        }
        finally
        {
            release.Set();
        }

        States(await DoneAsync(client, holding)).ShouldBe(["sent"]);
        factory.Secrets.Sets.Select(static set => (set.Secret.Name, set.Value)).Order().ShouldBe(
        [
            ("PR_UNBLOCK_CLAUDE_CODE_OAUTH_TOKEN", _pastedToken),
            ("PR_VERIFY_CLAUDE_CODE_OAUTH_TOKEN", _previousToken),
        ]);
    }

    /// <summary>The started account with its token pasted, on a leader whose one side is <paramref name="side"/>.</summary>
    private static async Task<AppFactory> OneAccountBesideAsync(FakePeerRotationInstance side)
    {
        AppFactory factory = new();
        PathReader reader = new();
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(reader));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new KeyStore()));
            services.Replace(ServiceDescriptor.Singleton(new PeerRegistry([new Peer(side, null, "unused")])));
        };
        using HttpClient client = factory.CreateMutatingClient();
        using (HttpResponseMessage added = await client.PostAsJsonAsync(new Uri("/api/accounts", UriKind.Relative), new { email = Email, browser = "edge", browserProfileDirectory = "Profile 2" }, TestContext.Current.CancellationToken))
        {
            added.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using (HttpResponseMessage pasted = await PasteTokenAsync(client, _pastedToken))
        {
            pasted.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        AnswerAll(reader, "PR_UNBLOCK_CLAUDE_CODE_OAUTH_TOKEN");
        return factory;
    }

    [Fact]
    public async Task ACostSettingsKeyWithSpacesAndCapitalsMatchesItsRowsAccount()
    {
        (AppFactory factory, _) = await TwoAccountsAsync(withKey: true, previousHasToken: false);
        await using AppFactory host = factory;
        using HttpClient client = factory.CreateMutatingClient();

        (string id, _) = await AcceptedAsync(client, new
        {
            rows = new[] { Row(Email, "PR_UNBLOCK", "key") },
            costSettings = new JsonObject { ["  " + Email.ToUpperInvariant() + " "] = BothOff() },
        });

        States(await DoneAsync(client, id)).ShouldBe(["sent"]);
        factory.Secrets.Sets.Select(static set => set.Secret.Name).ShouldBe(["PR_UNBLOCK_CLAUDE_API_KEY"]);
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

        JsonNode answer;
        try
        {
            (string id, _) = await AcceptedAsync(client, new
            {
                rows = new[] { Row(Email, "PR_UNBLOCK", "token"), Row(Previous, "PR_VERIFY", "token") },
            });
            answer = await DoneAsync(client, id);
        }
        finally
        {
            File.SetUnixFileMode(factory.AppData, mode);
        }

        factory.Secrets.Sets.Select(static set => set.Secret.Name).ShouldBe(["PR_UNBLOCK_CLAUDE_CODE_OAUTH_TOKEN"]);
        States(answer).ShouldBe(["failed", "notSent"]);
        answer["failedRows"]!.GetValue<int>().ShouldBe(2);
        answer["rows"]![0]!["message"]!.GetValue<string>().ShouldContain("The roster could not record it");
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
        hooked.OnRead = async path =>
        {
            if (path == "orgs/octo/actions/secrets/PR_UNBLOCK_CLAUDE_API_KEY")
            {
                await rosterFile.UpdateAsync(roster => roster.With(roster.Find(Parse(Email))! with { CostSettingsConfirmedOn = null }), CancellationToken.None);
            }
        };

        (string id, _) = await AcceptedAsync(client, new
        {
            rows = new[] { Row(Email, "PR_UNBLOCK", "key"), Row(Email, "PR_VERIFY", "key") },
            costSettings = new JsonObject { [Email] = BothOff() },
        });

        States(await DoneAsync(client, id)).ShouldBe(["sent", "sent"]);
        factory.Secrets.Sets.Select(static set => set.Secret.Name).ShouldBe(["PR_UNBLOCK_CLAUDE_API_KEY", "PR_VERIFY_CLAUDE_API_KEY"]);
        (await RosterAsync(factory)).Find(Parse(Email))!.CostSettingsConfirmedOn.ShouldBeNull("the date cleared after the first row's gate stays cleared only when the second row runs no gate");
    }

    [Fact]
    public async Task TheKeyCreditResetRunsOnceForTheKeySecretsOfEveryRow()
    {
        AppFactory factory = new();
        await using AppFactory host = factory;
        PathReader reader = new();
        AwaitedVariableWriter variables = new(expected: 2);
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(reader));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new KeyStore()));
            services.Replace(ServiceDescriptor.Singleton<IGhVariableWriter>(variables));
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
        reader.Answers["orgs/tako/actions/secrets/TAKO_LANE_CLAUDE_API_KEY"] = PathReader.Secret("TAKO_LANE_CLAUDE_API_KEY", "all");
        reader.Answers[ResetPath] = ResetVariable("all");
        reader.Answers["orgs/tako/actions/variables/" + KeyCreditReset.Name] = ResetVariable("private");

        (string id, _) = await AcceptedAsync(client, new
        {
            rows = new object[]
            {
                Row(Email, "PR_UNBLOCK", "key"),
                Row(Email, "PR_VERIFY", "key"),
                new { account = Email, role = new { prefix = "TAKO_LANE", organization = "tako" }, halves = "key" },
            },
            costSettings = new JsonObject { [Email] = BothOff() },
        });

        States(await DoneAsync(client, id)).ShouldBe(["sent", "sent", "sent"]);
        factory.Secrets.Sets.Count.ShouldBe(3);
        await variables.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        variables.Calls.ShouldBe(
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
        public Func<string, Task>? OnRead { get; set; }

        public async Task<Result<JsonNode, GhApiFailure>> GetAsync(string path, CancellationToken cancellationToken)
        {
            if (OnRead is not null)
            {
                await OnRead(path);
            }

            return await inner.GetAsync(path, cancellationToken);
        }
    }

    /// <summary>
    /// Records each variable PATCH after yielding the thread, as a real write
    /// would, and completes <see cref="Reached"/> once <c>expected</c> have landed.
    /// </summary>
    private sealed class AwaitedVariableWriter(int expected) : IGhVariableWriter
    {
        private readonly ConcurrentQueue<(string Organization, string Name, string Value, string Visibility)> _calls = new();

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyCollection<(string Organization, string Name, string Value, string Visibility)> Calls => _calls;

        public async Task<Result<Unit, GhApiFailure>> SetOrganizationVariableAsync(string organization, string name, string value, VariableVisibility visibility, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(visibility);
            await Task.Yield();
            _calls.Enqueue((organization, name, value, visibility.Kind));
            if (_calls.Count >= expected)
            {
                Reached.TrySetResult();
            }

            return Result<Unit, GhApiFailure>.Success(Unit.Value);
        }
    }
}
