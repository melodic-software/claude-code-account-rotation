using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Tests.Adapters;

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
            new LoginCommands(StartAndEndWhenSilent, cli, cli),
            new LoginFolders(
                new ProfileFolderStore(Profiles, new RecordingLogger<ProfileFolderStore>()),
                new ClaudeStateFile(Path.Combine(_root, ".claude.json")),
                SessionFamilies: withFamilies ? _families : null),
            _gate,
            TimeProvider.System,
            _logger);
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
    public async Task ATokenFamilyLoginNeedsANonDefaultIdAndConfiguredStorage()
    {
        using ClaudeCliLoginSessionRunner runner = Runner();
        using ClaudeCliLoginSessionRunner bare = Runner(withFamilies: false);

        (await runner.StartSessionFamilyAsync(Email, SessionFamilyId.Default, TestContext.Current.CancellationToken)).Error
            .ShouldBe(new SessionFamilyLoginError(SessionFamilyLoginErrorKind.CouldNotStart, "A login for another token family needs an id other than the default one."));
        (await bare.StartSessionFamilyAsync(Email, Second, TestContext.Current.CancellationToken)).Error
            .ShouldBe(new SessionFamilyLoginError(SessionFamilyLoginErrorKind.CouldNotStart, "Session family storage is not configured."));
    }

    [Fact]
    public async Task ASecondTokenFamilyLoginForTheAccountIsRefusedWhileOneRuns()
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
            .ShouldBe(new SessionFamilyLoginError(SessionFamilyLoginErrorKind.LoginInProgress, "a token family login for parked@example.com is already running; finish it, cancel it, or let it expire first"));
    }

    [Fact]
    public async Task CancellingOrReplacingASessionFamilyLoginFreesTheAccountImmediately()
    {
        using ClaudeCliLoginSessionRunner runner = Runner();
        LoginSession first = (await runner.StartSessionFamilyAsync(Email, Second, TestContext.Current.CancellationToken)).Value;
        ScriptedLoginChild firstChild = _script.Last;

        LoginSession cancelled = runner.Cancel(first.Id).ShouldNotBeNull();
        cancelled.State.ShouldBe(LoginSessionState.Cancelled);
        firstChild.Killed.ShouldBeTrue();
        runner.IsSessionFamilyLoginRunning(Email).ShouldBeFalse();
        runner.Cancel(first.Id)!.State.ShouldBe(LoginSessionState.Cancelled);

        LoginSession second = (await runner.StartSessionFamilyAsync(Email, Second, TestContext.Current.CancellationToken)).Value;
        ScriptedLoginChild secondChild = _script.Last;
        second.Id.ShouldNotBe(first.Id);

        LoginSession replaced = (await runner.StartSessionFamilyAsync(Email, Second, replace: true, TestContext.Current.CancellationToken)).Value;
        replaced.Id.ShouldNotBe(second.Id);
        secondChild.Killed.ShouldBeTrue();
        runner.Status(second.Id)!.State.ShouldBe(LoginSessionState.Cancelled);
        runner.IsSessionFamilyLoginRunning(Email).ShouldBeTrue();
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
    [InlineData("123456", "that looks like the 6-digit email verification code; enter it in the browser first, then paste the longer code#state shown after you sign in")]
    [InlineData("123 456", "that looks like the 6-digit email verification code; enter it in the browser first, then paste the longer code#state shown after you sign in")]
    [InlineData("123-456", "that looks like the 6-digit email verification code; enter it in the browser first, then paste the longer code#state shown after you sign in")]
    [InlineData("https://claude.ai/oauth/authorize?code=true", "that looks like a web address, not a login code; open it in the browser and paste the code#state shown after you sign in")]
    [InlineData("abc def#state", "a login code contains no spaces; paste just the code#state from the browser")]
    [InlineData("onlyonepart", "a login code has two parts separated by # (code#state); copy the whole code from the browser")]
    [InlineData("#missingcode", "a login code has two parts separated by # (code#state); copy the whole code from the browser")]
    [InlineData("missingstate#", "a login code has two parts separated by # (code#state); copy the whole code from the browser")]
    [InlineData("a#b#c", "a login code has two parts separated by # (code#state); copy the whole code from the browser")]
    [InlineData("bad!#state?", "that does not look like a valid login code; copy just the code#state from the browser")]
    public async Task ACodeThatCannotBeTypedIsRefused(string? code, string why)
    {
        using ClaudeCliLoginSessionRunner runner = Runner();
        LoginSession started = (await runner.StartAsync(Email, Folder, TestContext.Current.CancellationToken)).Value;

        (await runner.SubmitCodeAsync(started.Id, code!, TestContext.Current.CancellationToken)).Error.ShouldBe(why);
        (await runner.SubmitCodeAsync(started.Id, new string('c', 257), TestContext.Current.CancellationToken)).Error
            .ShouldBe("that is longer than any login code; paste just the code");

        _script.Last.CodesWritten.ShouldBeEmpty();
        runner.Status(started.Id)!.State.ShouldBe(LoginSessionState.Pending);
    }

    [Fact]
    public async Task ACodeIsTrimmedAndMayBeAsLongAsTheLimit()
    {
        string code = new string('c', 127) + "#" + new string('s', 128);
        using ClaudeCliLoginSessionRunner runner = Runner();
        LoginSession started = (await runner.StartAsync(Email, Folder, TestContext.Current.CancellationToken)).Value;

        await runner.SubmitCodeAsync(started.Id, " " + code + "\n", TestContext.Current.CancellationToken);

        _script.Last.CodesWritten.ShouldBe([code]);
    }

    [Fact]
    public async Task ARealisticOAuthCallbackCodeIsAcceptedAfterAnAccidentalOtpPaste()
    {
        const string realistic = "SyntheticOAuthCodePart0123456789abcdefghABCDEFGH#SyntheticPkceState0123456789abcdefghABCDEFG";
        using ClaudeCliLoginSessionRunner runner = Runner();
        LoginSession started = (await runner.StartAsync(Email, Folder, TestContext.Current.CancellationToken)).Value;

        Result<LoginSession, string> otp = await runner.SubmitCodeAsync(started.Id, "482910", TestContext.Current.CancellationToken);
        otp.IsFailure.ShouldBeTrue();
        otp.Error.ShouldContain("email verification code");

        await runner.SubmitCodeAsync(started.Id, realistic, TestContext.Current.CancellationToken);

        _script.Last.CodesWritten.ShouldBe([realistic]);
    }
}
