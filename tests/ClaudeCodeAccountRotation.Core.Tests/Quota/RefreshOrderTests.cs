using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.Core.Tests.Quota;

public sealed class RefreshOrderTests
{
    private static readonly DateTimeOffset _noon = new(2026, 9, 7, 12, 0, 0, TimeSpan.Zero);

    private static RefreshCandidate Candidate(string email, DateTimeOffset? lastReadAt) =>
        new(new AccountEmail(email), lastReadAt);

    [Fact]
    public void AnAccountNeverReadComesFirst()
    {
        IReadOnlyList<RefreshCandidate> ordered = RefreshOrder.Order(
        [
            Candidate("dev.a@example.com", _noon),
            Candidate("dev.b@example.com", null),
        ]);

        ordered.Select(candidate => candidate.Email.Value).ShouldBe(["dev.b@example.com", "dev.a@example.com"]);
    }

    [Fact]
    public void TheOldestReadComesBeforeTheNewest()
    {
        IReadOnlyList<RefreshCandidate> ordered = RefreshOrder.Order(
        [
            Candidate("dev.a@example.com", _noon),
            Candidate("dev.b@example.com", _noon.AddMinutes(-30)),
            Candidate("dev.c@example.com", _noon.AddMinutes(-10)),
        ]);

        ordered.Select(candidate => candidate.Email.Value)
            .ShouldBe(["dev.b@example.com", "dev.c@example.com", "dev.a@example.com"]);
    }

    [Fact]
    public void AccountsReadAtTheSameInstantAreOrderedByEmail()
    {
        IReadOnlyList<RefreshCandidate> ordered = RefreshOrder.Order(
        [
            Candidate("dev.c@example.com", _noon),
            Candidate("dev.a@example.com", _noon),
            Candidate("dev.b@example.com", _noon),
        ]);

        ordered.Select(candidate => candidate.Email.Value)
            .ShouldBe(["dev.a@example.com", "dev.b@example.com", "dev.c@example.com"]);
    }
}
