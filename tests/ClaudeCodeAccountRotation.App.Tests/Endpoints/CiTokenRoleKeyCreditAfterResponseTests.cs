using System.Net;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.Core;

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
            await SendWhileResetPatchIsHeldAsync(client => PushAsync(client, Roles("PR_UNBLOCK")));

        statusCode.ShouldBe(HttpStatusCode.OK, body);
        finishedAtAnswer.ShouldBeFalse("an answer that waited for the PATCH arrives only after the writer lets it finish");
    }

    /// <summary>A rostered account with its key stored and every variable PATCH held open until the test lets it go.</summary>
    private static async Task<(HttpStatusCode StatusCode, string Body, bool FinishedAtAnswer)> SendWhileResetPatchIsHeldAsync(Func<HttpClient, Task<HttpResponseMessage>> send)
    {
        HeldVariableWriter held = new();
        (AppFactory factory, PathReader reader) = await StartAsync(withKey: true, TestContext.Current.CancellationToken, variables: held);
        await using AppFactory host = factory;
        using HttpClient client = factory.CreateMutatingClient();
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
