using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.DependencyInjection;

namespace ClaudeCodeAccountRotation.App.Tests.Adapters;

[Collection(StandInScripts.Name)]
public sealed class ClaudeCliProcessAuthStatusTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));

    public ClaudeCliProcessAuthStatusTests() => Directory.CreateDirectory(_root);

    /// <summary>The CLI's default layout, under which the child gets no <c>CLAUDE_CONFIG_DIR</c>.</summary>
    private static readonly Result<string?, string> _defaultLayout = Result<string?, string>.Success(null);

    public static bool OnWindows => OperatingSystem.IsWindows();

    private ClaudeExecutable FakeCli(string body, string? directory = null)
    {
        string folder = directory ?? _root;
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "claude.cmd");
        File.WriteAllText(path, "@echo off\r\n" + body + "\r\n");
        return new ClaudeExecutable(Path.Combine(Environment.SystemDirectory, "cmd.exe"), [], Shim: path);
    }

    /// <summary>
    /// A stand-in CLI started the way production starts one. Windows goes through
    /// the batch shim; Unix runs a shebang script as the executable. Same
    /// <see cref="ClaudeExecutable"/> path either way, not a separate runner.
    /// </summary>
    private ClaudeExecutable ShellCli(string unixBody, string windowsBody)
    {
        if (OperatingSystem.IsWindows())
        {
            return FakeCli(windowsBody);
        }

        string path = Path.Combine(_root, "claude.sh");
        File.WriteAllText(path, "#!/bin/sh\n" + unixBody + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new ClaudeExecutable(path, []);
    }

    [Fact(SkipUnless = nameof(OnWindows), Skip = "The fake CLI is a Windows batch file")]
    public async Task AShimPathHoldingACommandSeparatorIsRunAsOneOperand()
    {
        ClaudeExecutable cli = FakeCli("echo {\"loggedIn\":true,\"email\":\"a@example.com\"}", Path.Combine(_root, "npm&tools"));
        ClaudeCliProcessAuthStatus reader = new(cli, _defaultLayout, TimeSpan.FromSeconds(30), new RecordingLogger<ClaudeCliProcessAuthStatus>());

        Result<ClaudeAuthStatus, string> result = await reader.ReadAsync(null, TestContext.Current.CancellationToken);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error : "");
        result.Value.Email.ShouldBe("a@example.com");
    }

    [Fact(SkipUnless = nameof(OnWindows), Skip = "The fake CLI is a Windows batch file")]
    public async Task AnArgumentHoldingACommandSeparatorRunsNothingUnderTheRealInterpreter()
    {
        ClaudeExecutable cli = FakeCli("echo ARGS=%*");
        using System.Diagnostics.Process process = new()
        {
            StartInfo = cli.StartInfo(["auth", "login", "--email", "a&whoami&b@x.com"], configDirectory: null),
        };
        process.Start();

        string output = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        string error = await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        output.ShouldNotContain(Environment.UserName, Case.Insensitive, "whoami must never have run");
        output.ShouldContain("\"a&whoami&b@x.com\"");
        error.ShouldBeEmpty();
    }

    [Fact(SkipUnless = nameof(OnWindows), Skip = "The fake CLI is a Windows batch file")]
    public async Task ParsesTheStatusJsonAndPassesTheConfigDirectory()
    {
        ClaudeExecutable cli = FakeCli("set \"dir=%CLAUDE_CONFIG_DIR:\\=/%\"\r\necho {\"loggedIn\":true,\"email\":\"a@example.com\",\"authMethod\":\"claude.ai\",\"orgName\":\"Personal\",\"subscriptionType\":\"max\",\"projectsDirectory\":\"%dir%/projects\"}");
        ClaudeCliProcessAuthStatus reader = new(cli, _defaultLayout, TimeSpan.FromSeconds(30), new RecordingLogger<ClaudeCliProcessAuthStatus>());

        Result<ClaudeAuthStatus, string> result = await reader.ReadAsync(_root, TestContext.Current.CancellationToken);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error : "");
        result.Value.Email.ShouldBe("a@example.com");
        result.Value.LoggedIn.ShouldBeTrue();
        result.Value.SubscriptionType.ShouldBe("max");
        result.Value.ProjectsDirectory.ShouldBe(_root.Replace('\\', '/') + "/projects");
    }

    [Fact(SkipUnless = nameof(OnWindows), Skip = "The fake CLI is a Windows batch file")]
    public async Task ANonZeroExitReportsTheExitCodeAndLogsWhatTheChildPrintedRatherThanReturningIt()
    {
        ClaudeExecutable cli = FakeCli("echo not logged in 1>&2\r\nexit /b 3");
        RecordingLogger<ClaudeCliProcessAuthStatus> logger = new();
        ClaudeCliProcessAuthStatus reader = new(cli, _defaultLayout, TimeSpan.FromSeconds(30), logger);

        Result<ClaudeAuthStatus, string> result = await reader.ReadAsync(null, TestContext.Current.CancellationToken);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldContain("exited with code 3");
        result.Error.ShouldNotContain("not logged in");
        logger.Lines.ShouldContain(line => line.Contains("not logged in", StringComparison.Ordinal));
    }

    [Fact(SkipUnless = nameof(OnWindows), Skip = "The fake CLI is a Windows batch file")]
    public async Task AFailedLogoutKeepsTheChildOutputOutOfTheRefusalTheCallerGets()
    {
        ClaudeExecutable cli = FakeCli("echo sk-ant-secret-looking-text 1>&2\r\nexit /b 1");
        RecordingLogger<ClaudeCliProcessAuthStatus> logger = new();
        ClaudeCliProcessAuthStatus reader = new(cli, _defaultLayout, TimeSpan.FromSeconds(30), logger);

        Result<Unit, string> result = await reader.LogoutAsync(_root, TestContext.Current.CancellationToken);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldNotContain("sk-ant-secret-looking-text");
        logger.Lines.ShouldContain(line => line.Contains("sk-ant-secret-looking-text", StringComparison.Ordinal));
    }

    [Fact(SkipUnless = nameof(OnWindows), Skip = "The fake CLI is a Windows batch file")]
    public async Task AHungProcessIsKilledAtTheTimeout()
    {
        ClaudeExecutable cli = FakeCli("ping -n 30 127.0.0.1 >nul");
        ClaudeCliProcessAuthStatus reader = new(cli, _defaultLayout, TimeSpan.FromMilliseconds(500), new RecordingLogger<ClaudeCliProcessAuthStatus>());

        Result<ClaudeAuthStatus, string> result = await reader.ReadAsync(null, TestContext.Current.CancellationToken);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldContain("timed out");
    }

    [Fact]
    public async Task ANonZeroExitKeepsAStderrSentinelOutOfABoundedFailure()
    {
        const string head = "HEAD_SENTINEL_9f2e";
        const string tail = "TAIL_SENTINEL_9f2e";
        string payloadPath = Path.Combine(_root, "payload.txt");
        await File.WriteAllTextAsync(payloadPath, head + new string('A', 500) + tail, TestContext.Current.CancellationToken);
        ClaudeExecutable cli = ShellCli(
            "cat '" + payloadPath + "' >&2\nexit 3",
            "type \"" + payloadPath + "\" 1>&2\r\nexit /b 3");
        RecordingLogger<ClaudeCliProcessAuthStatus> logger = new();
        ClaudeCliProcessAuthStatus reader = new(cli, _defaultLayout, TimeSpan.FromSeconds(30), logger);

        Result<ClaudeAuthStatus, string> result = await reader.ReadAsync(null, TestContext.Current.CancellationToken);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldContain("exited with code 3");
        result.Error.ShouldNotContain(head);
        result.Error.ShouldNotContain(tail);
        result.Error.Length.ShouldBeLessThan(400);
        string logged = string.Join('\n', logger.Lines);
        logged.ShouldContain(head);
        logged.ShouldContain("(truncated)");
        logged.ShouldNotContain(tail);
    }

    [Fact]
    [SuppressMessage("Reliability", "S1215:GC.Collect should not be called", Justification = "Explicitly forces finalization to verify that killed child-process pipe reads do not surface UnobservedTaskException.")]
    public async Task ATimedOutChildReturnsATimeoutAndThePipesAreDrainedIntoTheLog()
    {
        const string sentinel = "TIMEOUT_STDERR_SENTINEL_9f2e";
        RecordingLogger<ClaudeCliProcessAuthStatus> logger = new();
        ClaudeCliProcessAuthStatus reader = new(
            ShellCli("echo " + sentinel + " >&2\nsleep 30", "echo " + sentinel + " 1>&2\r\nping -n 30 127.0.0.1 >nul"),
            _defaultLayout,
            TimeSpan.FromSeconds(1),
            logger);
        int unobservedReads = 0;
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            args.SetObserved();
            string text = args.Exception.ToString();
            if (text.Contains("ReadToEnd", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref unobservedReads);
            }
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            Result<ClaudeAuthStatus, string> result = await reader.ReadAsync(null, TestContext.Current.CancellationToken);

            result.IsFailure.ShouldBeTrue();
            result.Error.ShouldContain("timed out");
            result.Error.ShouldNotContain(sentinel);
            result.Error.Length.ShouldBeLessThan(400);
            string.Join('\n', logger.Lines).ShouldContain(sentinel);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            unobservedReads.ShouldBe(0);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    [Fact]
    public async Task ACallerCancellationStillThrowsAfterTheChildIsKilled()
    {
        ClaudeCliProcessAuthStatus reader = new(
            ShellCli("sleep 30", "ping -n 30 127.0.0.1 >nul"),
            _defaultLayout,
            TimeSpan.FromSeconds(30),
            new RecordingLogger<ClaudeCliProcessAuthStatus>());
        using CancellationTokenSource caller = new(TimeSpan.FromMilliseconds(300));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller.Token, TestContext.Current.CancellationToken);

        await Should.ThrowAsync<OperationCanceledException>(() => reader.ReadAsync(null, linked.Token));
    }

    /// <summary>A stand-in CLI that prints <paramref name="json"/> and exits with <paramref name="exitCode"/>.</summary>
    private ClaudeExecutable PrintingCli(string json, int exitCode) => ShellCli(
        "printf '%s\\n' '" + json + "'\nexit " + exitCode,
        "echo " + json + "\r\nexit /b " + exitCode);

    /// <summary>The documented exit code for a folder with no login is 1: https://code.claude.com/docs/en/cli-reference</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public async Task StatusJsonThatSaysLoggedOutIsANormalStatus(int exitCode)
    {
        ClaudeExecutable cli = PrintingCli("{\"loggedIn\":false}", exitCode);
        RecordingLogger<ClaudeCliProcessAuthStatus> logger = new();
        ClaudeCliProcessAuthStatus reader = new(cli, _defaultLayout, TimeSpan.FromSeconds(30), logger);

        Result<ClaudeAuthStatus, string> result = await reader.ReadAsync(null, TestContext.Current.CancellationToken);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error : "");
        result.Value.LoggedIn.ShouldBeFalse();
        logger.Lines.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("{\"loggedIn\":false}", 3)]
    [InlineData("{\"loggedIn\":true}", 1)]
    [InlineData("{\"error\":\"unavailable\"}", 1)]
    [InlineData("{\"loggedIn\":\"false\"}", 1)]
    [InlineData("[]", 1)]
    [InlineData("not json", 1)]
    public async Task ANonZeroExitThatIsNotALoggedOutAnswerIsStillAFailure(string printed, int exitCode)
    {
        ClaudeExecutable cli = PrintingCli(printed, exitCode);
        RecordingLogger<ClaudeCliProcessAuthStatus> logger = new();
        ClaudeCliProcessAuthStatus reader = new(cli, _defaultLayout, TimeSpan.FromSeconds(30), logger);

        Result<ClaudeAuthStatus, string> result = await reader.ReadAsync(null, TestContext.Current.CancellationToken);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldContain("exited with code " + exitCode);
        string.Join('\n', logger.Lines).ShouldContain(printed);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("not json")]
    public async Task AStatusThatIsNotAJsonObjectIsAFailure(string printed)
    {
        RecordingLogger<ClaudeCliProcessAuthStatus> logger = new();
        ClaudeCliProcessAuthStatus reader = new(PrintingCli(printed, exitCode: 0), _defaultLayout, TimeSpan.FromSeconds(30), logger);

        Result<ClaudeAuthStatus, string> result = await reader.ReadAsync(null, TestContext.Current.CancellationToken);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe("claude auth status printed no JSON object");
        string.Join('\n', logger.Lines).ShouldContain(printed);
    }

    /// <summary>Without a folder the status is the live one, wherever the configuration puts it and whatever the tool itself inherited.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStatusReadWithoutAFolderRunsUnderTheLiveFolder(bool stateFileInsideLiveFolder)
    {
        string seenPath = Path.Combine(_root, "seen.txt");
        string liveDirectory = Path.Combine(_root, ".claude");
        string stateFilePath = Path.Combine(stateFileInsideLiveFolder ? liveDirectory : _root, ".claude.json");
        ClaudeExecutable cli = ShellCli(
            "printf '%s' \"${CLAUDE_CONFIG_DIR-unset}\" > '" + seenPath + "'\nprintf '%s\\n' '{\"loggedIn\":true}'",
            "(if defined CLAUDE_CONFIG_DIR (echo %CLAUDE_CONFIG_DIR%) else (echo unset))> \"" + seenPath + "\"\r\necho {\"loggedIn\":true}");
        ClaudeCliProcessAuthStatus reader = new(
            cli,
            ClaudeCliUsageReader.ConfigDirectoryFor(liveDirectory, stateFilePath, homeDirectory: _root),
            TimeSpan.FromSeconds(30),
            new RecordingLogger<ClaudeCliProcessAuthStatus>());

        Result<ClaudeAuthStatus, string> result = await WithVariable(
            "CLAUDE_CONFIG_DIR",
            Path.Combine(_root, "elsewhere"),
            () => reader.ReadAsync(null, TestContext.Current.CancellationToken));

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error : "");
        string seen = await File.ReadAllTextAsync(seenPath, TestContext.Current.CancellationToken);
        seen.Trim().ShouldBe(stateFileInsideLiveFolder ? liveDirectory : "unset");
    }

    /// <summary>The composed reader, from the test host and with a stand-in for the CLI, runs under the folder the configuration names.</summary>
    [Fact]
    public async Task TheCompositionGivesTheStatusReaderTheConfiguredLiveFolder()
    {
        string seenPath = Path.Combine(_root, "seen.txt");
        ClaudeExecutable cli = ShellCli(
            "printf '%s' \"${CLAUDE_CONFIG_DIR-unset}\" > '" + seenPath + "'\nprintf '%s\\n' '{\"loggedIn\":true}'",
            "(if defined CLAUDE_CONFIG_DIR (echo %CLAUDE_CONFIG_DIR%) else (echo unset))> \"" + seenPath + "\"\r\necho {\"loggedIn\":true}");
        await using AppFactory factory = new();
        JsonObject configuration = JsonNode.Parse(await File.ReadAllTextAsync(factory.ConfigPath, TestContext.Current.CancellationToken))!.AsObject();
        configuration["claudeExecutable"] = cli.Shim ?? cli.FileName;
        configuration["stateFilePath"] = Path.Combine(factory.LiveDirectory, ".claude.json");
        await File.WriteAllTextAsync(factory.ConfigPath, configuration.ToJsonString(), TestContext.Current.CancellationToken);

        Result<ClaudeAuthStatus, string> result = await factory.Services.GetRequiredService<ClaudeCliProcessAuthStatus>()
            .ReadAsync(null, TestContext.Current.CancellationToken);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error : "");
        string seen = await File.ReadAllTextAsync(seenPath, TestContext.Current.CancellationToken);
        seen.Trim().ShouldBe(factory.LiveDirectory);
    }

    [Fact]
    public async Task ALiveFolderTheCliCannotBePointedAtIsAFailureAndRunsNothing()
    {
        string ranPath = Path.Combine(_root, "ran.txt");
        ClaudeExecutable cli = ShellCli("echo ran > '" + ranPath + "'", "echo ran> \"" + ranPath + "\"");
        RecordingLogger<ClaudeCliProcessAuthStatus> logger = new();
        ClaudeCliProcessAuthStatus reader = new(cli, Result<string?, string>.Failure("no such layout"), TimeSpan.FromSeconds(30), logger);

        Result<ClaudeAuthStatus, string> result = await reader.ReadAsync(null, TestContext.Current.CancellationToken);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe("no such layout");
        File.Exists(ranPath).ShouldBeFalse();
        logger.Warnings.ShouldHaveSingleItem().ShouldContain("no such layout");
    }

    [Fact]
    public async Task ALogoutThatExitsOneIsAFailureWhateverItPrints()
    {
        ClaudeExecutable cli = PrintingCli("{\"loggedIn\":false}", exitCode: 1);
        ClaudeCliProcessAuthStatus reader = new(cli, _defaultLayout, TimeSpan.FromSeconds(30), new RecordingLogger<ClaudeCliProcessAuthStatus>());

        Result<Unit, string> result = await reader.LogoutAsync(_root, TestContext.Current.CancellationToken);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldContain("exited with code 1");
    }

    private static T WithVariable<T>(string name, string value, Func<T> act)
    {
        string? before = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
        try
        {
            return act();
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, before);
        }
    }

    [Theory]
    [InlineData("CLAUDE_CODE_OAUTH_TOKEN")]
    [InlineData("ANTHROPIC_API_KEY")]
    [InlineData("ANTHROPIC_AUTH_TOKEN")]
    [InlineData("CLAUDE_CODE_OAUTH_REFRESH_TOKEN")]
    [InlineData("ANTHROPIC_PROFILE")]
    [InlineData("ANTHROPIC_CONFIG_DIR")]
    [InlineData("ANTHROPIC_FEDERATION_RULE_ID")]
    [InlineData("CLAUDE_CODE_USE_BEDROCK")]
    [InlineData("CLAUDE_CODE_USE_VERTEX")]
    [InlineData("CLAUDE_CODE_USE_FOUNDRY")]
    [InlineData("CLAUDE_CODE_USE_MANTLE")]
    [InlineData("CLAUDE_CODE_USE_ANTHROPIC_AWS")]
    [InlineData("CLAUDE_CODE_USE_ANTHROPIC_GOOGLE_CLOUD")]
    [InlineData("CLAUDECODE")]
    [InlineData("CLAUDE_CODE_ENTRYPOINT")]
    [InlineData("CLAUDE_CODE_SESSION_ID")]
    [InlineData("CLAUDE_CODE_CHILD_SESSION")]
    [InlineData("CLAUDE_CODE_SESSION_ATTENDED")]
    [InlineData("CLAUDE_CODE_MESSAGING_SOCKET")]
    [InlineData("CLAUDE_CODE_MESSAGING_TOKEN")]
    public void EveryCommandStartsWithoutTheToolsOwnCredentialAndSessionVariables(string variable)
    {
        ClaudeExecutable executable = new(Path.Combine(_root, "claude"), []);

        WithVariable(variable, "inherited", () => executable.StartInfo(["auth", "status", "--json"], _root).Environment)
            .ShouldNotContainKey(variable);
    }

    /// <summary>The operator's own traffic setting picks no login, so only the usage read, which it would make stale, drops it.</summary>
    [Fact]
    public void ACommandOtherThanTheUsageReadKeepsTheOperatorsTrafficSetting()
    {
        const string variable = "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC";
        ClaudeExecutable executable = new(Path.Combine(_root, "claude"), []);

        WithVariable(variable, "1", () => executable.StartInfo(["auth", "login"], _root).Environment[variable])
            .ShouldBe("1");
    }

    /// <summary>The terminal-backed child is started through another process, so its environment is checked from inside the child.</summary>
    [Fact]
    public async Task AChildOnAPseudoTerminalStartsWithoutTheToolsOwnCredentialVariables()
    {
        const string variable = "CLAUDE_CODE_OAUTH_TOKEN";
        ClaudeExecutable cli = ShellCli(
            "echo \"variable=${" + variable + "-unset}.\"",
            "if defined " + variable + " (echo variable=%" + variable + "%.) else (echo variable=unset.)");
        Result<ILoginChild, string> started = WithVariable(variable, "inherited", () => PseudoTerminalChild.Factory(cli)(["setup-token"], _root));
        started.IsSuccess.ShouldBeTrue(started.IsFailure ? started.Error : "");
        using ILoginChild child = started.Value;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        string seen = string.Empty;
        while (await child.ReadAsync(timeout.Token) is string chunk)
        {
            seen += chunk;
        }

        seen.ShouldContain("variable=unset.");
    }

    [Fact]
    public async Task UnparsableStatusJsonDoesNotReturnTheBody()
    {
        const string sentinel = "sk-ant-NOJSON-9f2e";
        RecordingLogger<ClaudeCliProcessAuthStatus> logger = new();
        ClaudeExecutable cli = ShellCli(
            "printf '%s\\n' '" + sentinel + " is not json'",
            "echo " + sentinel + " is not json");
        ClaudeCliProcessAuthStatus reader = new(cli, _defaultLayout, TimeSpan.FromSeconds(30), logger);

        Result<ClaudeAuthStatus, string> result = await reader.ReadAsync(null, TestContext.Current.CancellationToken);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe("claude auth status printed no JSON object");
        result.Error.ShouldNotContain(sentinel);
        string.Join('\n', logger.Lines).ShouldContain(sentinel);
        string.Join('\n', logger.Lines).ShouldNotContain("(truncated)");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
