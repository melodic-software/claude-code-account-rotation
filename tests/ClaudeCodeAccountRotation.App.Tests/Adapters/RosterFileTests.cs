using System.Text;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.App.Tests.Adapters;

public sealed class RosterFileTests : IDisposable
{
    private readonly string _appData = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));

    private static AccountEmail Email(string value) => AccountEmail.Parse(value).Value;

    public void Dispose()
    {
        if (Directory.Exists(_appData))
        {
            Directory.Delete(_appData, recursive: true);
        }
    }

    private async Task WriteRosterAsync(string json, Encoding? encoding = null)
    {
        Directory.CreateDirectory(_appData);
        await File.WriteAllTextAsync(Path.Combine(_appData, RosterFile.FileName), json, encoding ?? Encoding.Default, TestContext.Current.CancellationToken);
    }

    private static async Task<RosterEntry> FindAAsync(RosterFile file) =>
        (await file.ReadAsync(TestContext.Current.CancellationToken)).Find(Email("a@example.com")).ShouldNotBeNull();

    [Fact]
    public async Task AnAbsentFileReadsAsAnEmptyRoster()
    {
        using RosterFile file = new(_appData);

        (await file.ReadAsync(TestContext.Current.CancellationToken)).Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task EveryFieldRoundTrips()
    {
        using RosterFile file = new(_appData);
        RosterEntry entry = new(
            Email("a@example.com"),
            "work",
            BrowserFamily.Brave,
            "Profile 3",
            Paused: true,
            Notes: "the weekly one",
            CiTokenGeneratedOn: new DateOnly(2026, 1, 15));

        await file.UpdateAsync(roster => roster.With(entry), TestContext.Current.CancellationToken);

        RosterEntry stored = await FindAAsync(file);
        stored.ShouldBe(entry);
    }

    [Fact]
    public async Task ARosterFileWrittenBeforeTheCiTokenFieldExistedStillLoads()
    {
        await WriteRosterAsync("""{ "accounts": [ { "email": "a@example.com", "alias": "work", "paused": false } ] }""");
        using RosterFile file = new(_appData);

        RosterEntry stored = await FindAAsync(file);

        stored.Alias.ShouldBe("work");
        stored.CiTokenGeneratedOn.ShouldBeNull();
    }

    [Fact]
    public async Task AHandEditedSecretGitHubWouldRefuseReadsAsNoSecret()
    {
        await WriteRosterAsync("""{ "accounts": [ { "email": "a@example.com", "ciTokenGeneratedOn": "2026-10-06", "ciTokenSecret": { "name": "GITHUB_X", "repository": "octo/repo" } } ] }""");
        using RosterFile file = new(_appData);

        RosterEntry stored = await FindAAsync(file);

        stored.CiTokenGeneratedOn.ShouldBe(new DateOnly(2026, 10, 6));
        stored.CiTokenSecret.ShouldBeNull();
    }

    [Fact]
    public async Task AnUnparsableFileReadsAsEmptyRatherThanThrowing()
    {
        await WriteRosterAsync("{ not json");
        using RosterFile file = new(_appData);

        (await file.ReadAsync(TestContext.Current.CancellationToken)).Entries.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{ "accounts": [ { "email": "a@example.com", "alias": "work" }, { "email": "b@exam""")]
    [InlineData("[]")]
    [InlineData("""{ "accounts": { "email": "a@example.com" } }""")]
    [InlineData("""{ "accounts": [ { "email": "a@example.com" } ], "accounts": [] }""")]
    [InlineData("""{ "accounts": [ { "email": "a@example.com", "alias": "work", "alias": "home" } ] }""")]
    [InlineData("""{ "accounts": [ { "email": "a@example.com", "alias": "work" }, { "email": "b.example.com", "alias": "home" } ] }""")]
    [InlineData("""{ "accounts": [ { "email": "a@example.com", "alias": "café" } ] }""")]
    [InlineData("""{ "accounts": [ { "email": "a@example.com", "alias": "\uD800" } ] }""")]
    [InlineData("""{ "accounts": [ { "email": "a@example.com", "alias": "work" }, { "email": "a@example.com", "alias": "home" } ] }""")]
    public async Task AFileThatCannotBeReadInFullIsNeverOverwritten(string json)
    {
        await WriteRosterAsync(json, Encoding.Latin1);
        using RosterFile file = new(_appData);
        using RosterFile peer = new(Path.Combine(_appData, "peer"));
        await peer.UpdateAsync(static roster => roster.With(new RosterEntry(Email("c@example.com"))), TestContext.Current.CancellationToken);
        RosterSnapshot remote = await peer.ReadSnapshotAsync(TestContext.Current.CancellationToken);

        IOException update = await Should.ThrowAsync<IOException>(() =>
            file.UpdateAsync(static roster => roster.With(new RosterEntry(Email("c@example.com"))), TestContext.Current.CancellationToken));
        await Should.ThrowAsync<IOException>(() => file.MergeFromPeerAsync(remote, TestContext.Current.CancellationToken));

        update.Message.ShouldContain(RosterFile.FileName);
        (await File.ReadAllTextAsync(Path.Combine(_appData, RosterFile.FileName), Encoding.Latin1, TestContext.Current.CancellationToken)).ShouldBe(json);
    }

    [Theory]
    [InlineData("a@example.com", "a@example.com", true)]
    [InlineData("a@example.com", "A@Example.COM", true)]
    [InlineData("a@example.com", " a@example.com ", true)]
    [InlineData("a@example.com", "a+ci@example.com", false)]
    public async Task AnAccountIsListedTwiceWhenAnEditWouldReplaceBothEntries(string first, string second, bool twice)
    {
        await WriteRosterAsync($$"""{ "accounts": [ { "email": "b@example.com" }, { "email": "{{first}}" }, { "email": "{{second}}" } ] }""");
        using RosterFile file = new(_appData);

        string? problem = (await file.ReadWithProblemAsync(TestContext.Current.CancellationToken)).Problem;

        (new Roster([new RosterEntry(Email(first))]).With(new RosterEntry(Email(second))).Entries.Count == 1).ShouldBe(twice);
        (problem is not null).ShouldBe(twice);
        if (twice)
        {
            problem.ShouldNotBeNull().ShouldContain("account 3 has the same email address as an account before it");
            problem.ShouldNotContain("@");
        }
    }

    [Fact]
    public async Task AFileWithAByteOrderMarkIsReadAndCanBeUpdated()
    {
        Directory.CreateDirectory(_appData);
        await File.WriteAllTextAsync(
            Path.Combine(_appData, RosterFile.FileName),
            """{ "accounts": [ { "email": "a@example.com", "alias": "work" } ] }""",
            Encoding.UTF8,
            TestContext.Current.CancellationToken);
        using RosterFile file = new(_appData);

        (await FindAAsync(file)).Alias.ShouldBe("work");
        await file.UpdateAsync(static roster => roster.With(new RosterEntry(Email("b@example.com"))), TestContext.Current.CancellationToken);

        (await FindAAsync(file)).Alias.ShouldBe("work");
    }

    [Fact]
    public async Task ACorrectedFileCanBeUpdatedAgain()
    {
        await WriteRosterAsync("{ not json");
        using RosterFile file = new(_appData);
        await Should.ThrowAsync<IOException>(() =>
            file.UpdateAsync(static roster => roster.With(new RosterEntry(Email("b@example.com"))), TestContext.Current.CancellationToken));

        await WriteRosterAsync("""{ "accounts": [ { "email": "a@example.com", "alias": "work" } ] }""");
        await file.UpdateAsync(static roster => roster.With(new RosterEntry(Email("b@example.com"))), TestContext.Current.CancellationToken);

        (await FindAAsync(file)).Alias.ShouldBe("work");
    }
}
