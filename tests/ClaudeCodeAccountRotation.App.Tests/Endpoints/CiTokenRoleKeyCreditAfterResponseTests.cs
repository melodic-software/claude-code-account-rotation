using System.Net;
using System.Net.Http.Json;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

/// <summary>
/// The KEY_CREDIT_RESET_AT PATCH only logs, so a key push answers without
/// waiting for it: the response is back while the PATCH is still running.
/// </summary>
public sealed partial class CiTokenRoleEndpointTests
{
    [Fact]
    public async Task AssigningAKeyAnswersBeforeTheResetPatchFinishes()
    {
        (HttpStatusCode statusCode, string body, bool finishedAtAnswer) =
            await SendWhileResetPatchIsHeldAsync(client => AssignRoleAsync(client, new { prefix = "PR_UNBLOCK", organization = "octo" }, "key"));

        statusCode.ShouldBe(HttpStatusCode.OK, body);
        finishedAtAnswer.ShouldBeFalse("an answer that waited for the PATCH arrives only after the writer lets it finish");
    }

    [Fact]
    public async Task PushingAKeyAnswersBeforeTheResetPatchFinishes()
    {
        (HttpStatusCode statusCode, string body, bool finishedAtAnswer) =
            await SendWhileResetPatchIsHeldAsync(client => PushAsync(client, new { roles = new[] { new { prefix = "PR_UNBLOCK", organization = "octo" } } }));

        statusCode.ShouldBe(HttpStatusCode.OK, body);
        finishedAtAnswer.ShouldBeFalse("an answer that waited for the PATCH arrives only after the writer lets it finish");
    }

    /// <summary>A rostered account with its key stored and every variable PATCH held open until the test lets it go.</summary>
    private static async Task<(HttpStatusCode StatusCode, string Body, bool FinishedAtAnswer)> SendWhileResetPatchIsHeldAsync(Func<HttpClient, Task<HttpResponseMessage>> send)
    {
        AppFactory factory = new();
        await using AppFactory host = factory;
        PathReader reader = new();
        HeldVariableWriter held = new();
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(reader));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new KeyStore()));
            services.Replace(ServiceDescriptor.Singleton<IGhVariableWriter>(held));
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

        AnswerAll(reader, "PR_UNBLOCK_CLAUDE_API_KEY");
        reader.Answers[ResetPath] = ResetVariable("all");
        try
        {
            using HttpResponseMessage answered = await send(client).WaitAsync(HeldVariableWriter.HeldFor * 2, TestContext.Current.CancellationToken);
            bool finishedAtAnswer = held.Finished;
            string body = await answered.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            return (answered.StatusCode, body, finishedAtAnswer);
        }
        finally
        {
            held.Release.TrySetResult();
        }
    }

    /// <summary>
    /// A variable writer whose PATCH finishes when <see cref="Release"/> is set,
    /// or by itself after <see cref="HeldFor"/>, so an answer that waits for it
    /// still arrives, with <see cref="Finished"/> already true.
    /// </summary>
    private sealed class HeldVariableWriter : IGhVariableWriter
    {
        public static readonly TimeSpan HeldFor = TimeSpan.FromSeconds(5);

        private volatile bool _finished;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Finished => _finished;

        public async Task<Result<Unit, GhApiFailure>> SetOrganizationVariableAsync(string organization, string name, string value, VariableVisibility visibility, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(HeldFor, CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _finished = true;
            return Result<Unit, GhApiFailure>.Success(Unit.Value);
        }
    }
}
