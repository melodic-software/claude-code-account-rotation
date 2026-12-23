using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

/// <summary>
/// Sequential secret writes shared by Push API key and Assign to role / Assign
/// roles: non-rate-limit failures let later writes run, a rate limit stops
/// every later write without calling the writer again, and <see cref="SecretWrites.Describe{TItem}"/>
/// formats the combined outcome.
/// </summary>
public sealed class SecretWritesTests
{
    private static readonly AccountEmail _account = AccountEmail.Parse("ci@example.com").Value;
    private static readonly SecretTarget _first = Target("PR_UNBLOCK_CLAUDE_API_KEY");
    private static readonly SecretTarget _second = Target("PR_VERIFY_CLAUDE_API_KEY");
    private static readonly SecretTarget _third = Target("INTAKE_CLAUDE_API_KEY");
    private static readonly DateTimeOffset _now = new(2026, 9, 7, 12, 0, 0, TimeSpan.Zero);

    private static SecretTarget Target(string name) =>
        new(new CiTokenSecret(name, CiSecretScope.Organization, "octo"), OrgSecretVisibility.All, []);

    [Fact]
    public async Task ContinuesAfterANonRateLimitFailureAndFormatsBothLists()
    {
        RecordingSecretWriter writer = new() { SetErrorFor = static secret => secret.Name == _first.Secret.Name ? "gh secret set exited with code 1" : null };
        TestClock clock = new(_now);
        List<string> setLogs = [];
        List<string> failedLogs = [];

        SecretWriteBatch<string> batch = await SecretWrites.SendAsync(
            [("first", _first, "v1"), ("second", _second, "v2")],
            writer,
            clock,
            (item, _) => setLogs.Add(item),
            (item, _) => failedLogs.Add(item));

        batch.RateLimited.ShouldBeFalse();
        batch.Sent.Select(static entry => (entry.Item, entry.Secret, entry.SetAt)).ShouldBe([("second", _second, clock.GetUtcNow())]);
        batch.Failed.ShouldBe(["PR_UNBLOCK_CLAUDE_API_KEY in org octo: gh secret set exited with code 1"]);
        writer.Sets.Select(static set => set.Secret.Name).ShouldBe(["PR_UNBLOCK_CLAUDE_API_KEY", "PR_VERIFY_CLAUDE_API_KEY"]);
        setLogs.ShouldBe(["second"]);
        failedLogs.ShouldBe(["first"]);
        SecretWrites.Describe(batch, _account, "No key secret was set.").ShouldBe(
            "Set PR_VERIFY_CLAUDE_API_KEY in org octo from ci@example.com. Not set: PR_UNBLOCK_CLAUDE_API_KEY in org octo: gh secret set exited with code 1.");
    }

    [Fact]
    public async Task StopsCallingTheWriterAfterARateLimitAndMarksLaterWritesNotSent()
    {
        RecordingSecretWriter writer = new() { SetErrorFor = static secret => secret.Name == _second.Secret.Name ? GhSecretWriter.RateLimitMessage : null };
        TestClock clock = new(_now);
        List<string> failedLogs = [];

        SecretWriteBatch<string> batch = await SecretWrites.SendAsync(
            [("first", _first, "v1"), ("second", _second, "v2"), ("third", _third, "v3")],
            writer,
            clock,
            static (_, _) => { },
            (item, _) => failedLogs.Add(item));

        batch.RateLimited.ShouldBeTrue();
        batch.Sent.Select(static entry => entry.Item).ShouldBe(["first"]);
        batch.Failed.ShouldBe(
        [
            "PR_VERIFY_CLAUDE_API_KEY in org octo: " + GhSecretWriter.RateLimitMessage,
            "INTAKE_CLAUDE_API_KEY in org octo: " + SecretWrites.RateLimitStop,
        ]);
        writer.Sets.Select(static set => set.Secret.Name).ShouldBe(["PR_UNBLOCK_CLAUDE_API_KEY", "PR_VERIFY_CLAUDE_API_KEY"]);
        failedLogs.ShouldBe(["second", "third"]);
    }

    [Fact]
    public async Task UsesTheNothingSetMessageWhenEveryWriteFails()
    {
        RecordingSecretWriter writer = new() { SetError = GhSecretWriter.RateLimitMessage };
        TestClock clock = new(_now);

        SecretWriteBatch<string> batch = await SecretWrites.SendAsync(
            [("first", _first, "v1")],
            writer,
            clock,
            static (_, _) => { },
            static (_, _) => { });

        batch.Sent.ShouldBeEmpty();
        SecretWrites.Describe(batch, _account, "Nothing was set.").ShouldBe(
            "Nothing was set. Not set: PR_UNBLOCK_CLAUDE_API_KEY in org octo: " + GhSecretWriter.RateLimitMessage + ".");
    }
}
