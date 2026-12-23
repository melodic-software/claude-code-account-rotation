using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Tests.Adapters;

/// <summary>What the login runner says when it refuses a session login, a sign-in code, or a child that printed no URL.</summary>
public sealed class ClaudeCliLoginRefusalTests : IDisposable
{
    private const string Account = "parked@example.com";
    private const string NoUrl = "the CLI printed no sign-in URL; run `claude auth login` by hand once to see what it says";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
    private readonly CredentialMutationGate _gate = new();
    private readonly LoginChildScript _script = new();
    private readonly RecordingLogger<ClaudeCliLoginSessionRunner> _logger = new();
    private readonly SessionFamilyStore _families;

    public ClaudeCliLoginRefusalTests()
    {
        _families = new SessionFamilyStore(Profiles);
        Directory.CreateDirectory(Folder);
    }

    public void Dispose()
    {
        _gate.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static AccountEmail Email => AccountEmail.Parse(Account).Value;

    private static SessionFamilyId Second => SessionFamilyId.Parse("session-2").Value;

    private string Profiles => Path.Combine(_root, "profiles");

    private string Folder => Path.Combine(Profiles, Account);

    private ClaudeCliLoginSessionRunner Runner(bool withFamilies = true)
    {
        AppFactory.CannedCli cli = new();
        return new(
            StartAndEndWhenSilent,
            new ProfileFolderStore(Profiles, new RecordingLogger<ProfileFolderStore>()),
            new ClaudeStateFile(Path.Combine(_root, ".claude.json")),
            _gate,
            cli,
            cli,
            TimeProvider.System,
            _logger,
            sessionFamilies: withFamilies ? _families : null);
    }

    private Result<ILoginChild, string> StartAndEndWhenSilent(IReadOnlyList<string> arguments, string configDirectory)
    {
        Result<ILoginChild, string> child = _script.Start(arguments, configDirectory);
        if (child.IsSuccess && !_script.PrintsUrl)
        {
            _script.Last.Exit();
        }

        return child;
    }

    [Fact]
    public async Task ASessionLoginNeedsANonDefaultIdAndConfiguredStorage()
    {
        using ClaudeCliLoginSessionRunner runner = Runner();
        using ClaudeCliLoginSessionRunner bare = Runner(withFamilies: false);

        (await runner.StartSessionFamilyAsync(Email, SessionFamilyId.Default, TestContext.Current.CancellationToken)).Error
            .ShouldBe(new SessionFamilyLoginError(SessionFamilyLoginErrorKind.CouldNotStart, "A login for another token family needs an id other than the default one."));
        (await bare.StartSessionFamilyAsync(Email, Second, TestContext.Current.CancellationToken)).Error
            .ShouldBe(new SessionFamilyLoginError(SessionFamilyLoginErrorKind.CouldNotStart, "Session family storage is not configured."));
    }

    [Fact]
    public async Task ASecondSessionLoginForTheAccountIsRefusedWhileOneRuns()
    {
        using ClaudeCliLoginSessionRunner runner = Runner();
        runner.IsSessionFamilyLoginRunning(Email).ShouldBeFalse();

        LoginSession started = (await runner.StartSessionFamilyAsync(Email, Second, TestContext.Current.CancellationToken)).Value;

        started.SessionFamily.ShouldBe(Second);
        runner.IsSessionFamilyLoginRunning(Email).ShouldBeTrue();
        runner.IsRunningAgainst(_families.SlotPathFor(Email, Second)).ShouldBeTrue();
        runner.IsRunningAgainst(_script.Last.ConfigDirectory).ShouldBeTrue();
        runner.IsRunningAgainst(Folder).ShouldBeFalse();
        (await runner.StartSessionFamilyAsync(Email, null, TestContext.Current.CancellationToken)).Error
            .ShouldBe(new SessionFamilyLoginError(SessionFamilyLoginErrorKind.LoginInProgress, "a token family login for parked@example.com is already running; finish it or let it expire first"));
    }

    [Fact]
    public async Task AnOccupiedSlotAndAChildThatDoesNotStartAreRefused()
    {
        using ClaudeCliLoginSessionRunner runner = Runner();
        SessionFamilyId taken = SessionFamilyId.Parse("session-3").Value;
        string slot = _families.SlotPathFor(Email, taken);
        Directory.CreateDirectory(slot);
        await CredentialFiles.WriteAsync(slot, "refresh-taken", TestContext.Current.CancellationToken);
        _script.StartError = "could not start claude";

        (await runner.StartSessionFamilyAsync(Email, taken, TestContext.Current.CancellationToken)).Error
            .ShouldBe(new SessionFamilyLoginError(SessionFamilyLoginErrorKind.CouldNotStart, "session session-3 for parked@example.com already exists or is in transit"));
        (await runner.StartSessionFamilyAsync(Email, Second, TestContext.Current.CancellationToken)).Error
            .ShouldBe(new SessionFamilyLoginError(SessionFamilyLoginErrorKind.CouldNotStart, "could not start claude"));
    }

    [Fact]
    public async Task ACliThatPrintsNoUrlFailsBothStarts()
    {
        _script.PrintsUrl = false;
        using ClaudeCliLoginSessionRunner runner = Runner();

        (await runner.StartAsync(Email, Folder, TestContext.Current.CancellationToken)).Error.ShouldBe(NoUrl);
        _script.Last.Killed.ShouldBeTrue();
        (await runner.StartSessionFamilyAsync(Email, Second, TestContext.Current.CancellationToken)).Error
            .ShouldBe(new SessionFamilyLoginError(SessionFamilyLoginErrorKind.CouldNotStart, NoUrl));
        _script.Last.Killed.ShouldBeTrue();
        _logger.Lines.Count(static line => line == "login for parked@example.com started").ShouldBe(2);
    }

    [Theory]
    [InlineData(null, "paste the code from the browser first")]
    [InlineData("  \r\n", "paste the code from the browser first")]
    [InlineData("a\nb", "a login code holds no line breaks or control characters")]
    public async Task ACodeThatCannotBeTypedIsRefused(string? code, string why)
    {
        using ClaudeCliLoginSessionRunner runner = Runner();
        LoginSession started = (await runner.StartAsync(Email, Folder, TestContext.Current.CancellationToken)).Value;

        (await runner.SubmitCodeAsync(started.Id, code!, TestContext.Current.CancellationToken)).Error.ShouldBe(why);
        (await runner.SubmitCodeAsync(started.Id, new string('c', 257), TestContext.Current.CancellationToken)).Error
            .ShouldBe("that is longer than any login code; paste just the code");

        _script.Last.CodesWritten.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACodeIsTrimmedAndMayBeAsLongAsTheLimit()
    {
        string code = new('c', 256);
        using ClaudeCliLoginSessionRunner runner = Runner();
        LoginSession started = (await runner.StartAsync(Email, Folder, TestContext.Current.CancellationToken)).Value;

        await runner.SubmitCodeAsync(started.Id, " " + code + "\n", TestContext.Current.CancellationToken);

        _script.Last.CodesWritten.ShouldBe([code]);
    }
}
