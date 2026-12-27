using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

[Collection(StandInScripts.Name)]
public sealed class PeerTests
{
    [Fact]
    public void APathForThePeerIsSpelledTheWayThePeerWillOpenIt()
    {
        Peer peer = new(new StubInstance(), null, "/mnt/c/store");
        string native = Path.Combine("C:", "store", ".transit", "wsl", "b@example.com.credentials.json");

        string spelled = peer.InPeerNamespace(native);

        spelled.ShouldBe("/mnt/c/store/.transit/wsl/b@example.com.credentials.json");
        spelled.ShouldNotContain("\\");
    }

    [Fact]
    public void ATrailingSeparatorOnTheStorePathDoesNotDoubleUp()
    {
        Peer peer = new(new StubInstance(), null, "/mnt/c/store/");

        peer.InPeerNamespace("x" + FileSystemCredentialPairStore.FileName)
            .ShouldBe("/mnt/c/store/.transit/wsl/x" + FileSystemCredentialPairStore.FileName);
    }

    [Fact]
    public void TheLaunchCommandNamesTheDistributionTheUserTheWrapperAndThePort()
    {
        IReadOnlyList<string> arguments = WslDistributionPeerHost.Arguments(
            new PeerLaunch("Some-Distribution", "someone", "/opt/rotation/claude-code-account-rotation", 48212));

        arguments.ShouldBe(
        [
            "-d", "Some-Distribution",
            "-u", "someone",
            "--exec", "/opt/rotation/claude-code-account-rotation-follower-log",
            "--follower", "/opt/rotation/claude-code-account-rotation",
            "--port", "48212",
        ]);
        string.Join(' ', arguments).ShouldNotContain("\\");
    }

    [Fact]
    public void ALaunchWithAConfigPathPassesItSoTheFollowerDoesNotWriteItselfALeadersDefault()
    {
        IReadOnlyList<string> arguments = WslDistributionPeerHost.Arguments(
            new PeerLaunch("Some-Distribution", "someone", "/opt/rotation/claude-code-account-rotation", 48212, "/mnt/c/tmp/follower.json"));

        arguments.ShouldBe(
        [
            "-d", "Some-Distribution",
            "-u", "someone",
            "--exec", "/opt/rotation/claude-code-account-rotation-follower-log",
            "--follower", "/opt/rotation/claude-code-account-rotation",
            "--port", "48212",
            "--config", "/mnt/c/tmp/follower.json",
        ]);
        arguments.TakeLast(2).ShouldBe(["--config", "/mnt/c/tmp/follower.json"]);
    }

    [Theory]
    [InlineData(null, FollowerUpgrade.LeaderVersionVariable + "/u")]
    [InlineData("", FollowerUpgrade.LeaderVersionVariable + "/u")]
    [InlineData("USERPROFILE/p", "USERPROFILE/p:" + FollowerUpgrade.LeaderVersionVariable + "/u")]
    public void TheLaunchHandsTheFollowerTheLeadersVersionThroughWslEnv(string? inherited, string expected)
    {
        // wsl.exe passes a Windows variable into the distribution only when WSLENV lists it:
        // https://learn.microsoft.com/en-us/windows/wsl/filesystems#share-environment-variables-between-windows-and-wsl-with-wslenv
        ProcessStartInfo start = WslDistributionPeerHost.StartInfo(
            new PeerLaunch("Some-Distribution", "someone", "/opt/rotation/claude-code-account-rotation", 48212),
            "2.1.0+abc",
            inherited);

        start.FileName.ShouldBe(Path.Combine(Environment.SystemDirectory, "wsl.exe"));
        start.Environment[FollowerUpgrade.LeaderVersionVariable].ShouldBe("2.1.0+abc");
        start.Environment["WSLENV"].ShouldBe(expected);
    }

    [Fact]
    public void TheRunningCheckListsWithoutStartingAndAsksForUtf8()
    {
        // --list only enumerates the service's distributions; WSL_UTF8=1 switches wsl.exe off UTF-16:
        // https://learn.microsoft.com/en-us/windows/wsl/basic-commands#list-installed-linux-distributions
        ProcessStartInfo start = WslDistributionPeerHost.RunningListStartInfo();

        start.FileName.ShouldBe(Path.Combine(Environment.SystemDirectory, "wsl.exe"));
        start.ArgumentList.ShouldBe(["--list", "--running", "--quiet"]);
        start.Environment["WSL_UTF8"].ShouldBe("1");
    }

    [Theory]
    [InlineData("Ubuntu-26.04\r\ndocker-desktop\r\n", true)]
    [InlineData("docker-desktop\r\nUbuntu-26.04\r\n", true)]
    [InlineData("ubuntu-26.04\r\n", true)]
    [InlineData("U\0b\0u\0n\0t\0u\0-\02\06\0.\00\04\0\r\0\n\0", true)]
    [InlineData("docker-desktop\r\n", false)]
    [InlineData("Ubuntu-26.04-old\r\n", false)]
    [InlineData("", false)]
    public void TheRunningCheckMatchesTheDistributionByLine(string output, bool listed) =>
        WslDistributionPeerHost.IsListed(output, "Ubuntu-26.04").ShouldBe(listed);

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The host is disposed on a task with a deadline; a using would dispose it again on the test thread and hang where the deadline should fail.")]
    public async Task DisposingAsTheChildExitsDoesNotDeadlock()
    {
        for (int i = 0; i < 50; i++)
        {
            WslDistributionPeerHost host = Host(ShortLivedChild);
            (await host.StartAsync(TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
            await Task.Delay(30 + (i % 40), TestContext.Current.CancellationToken);

            await DisposeWithinAsync(host);
        }
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The host is disposed on a task with a deadline; a using would dispose it again on the test thread and hang where the deadline should fail.")]
    public async Task DisposingKillsALiveChildWithoutDeadlock()
    {
        for (int i = 0; i < 10; i++)
        {
            WslDistributionPeerHost host = Host(LongLivedChild);
            (await host.StartAsync(TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
            host.IsRunning.ShouldBeTrue();

            await DisposeWithinAsync(host);

            host.IsRunning.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task AnExitCarriesTheGenerationOfTheChildThatExited()
    {
        using WslDistributionPeerHost host = Host(ShortLivedChild);
        host.Generation.ShouldBe(0);
        for (int generation = 1; generation <= 2; generation++)
        {
            TaskCompletionSource<PeerExitedEventArgs> exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnExited(object? sender, PeerExitedEventArgs exited) => exit.TrySetResult(exited);
            host.Exited += OnExited;

            (await host.StartAsync(TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
            PeerExitedEventArgs seen = await exit.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            host.Exited -= OnExited;

            seen.Generation.ShouldBe(generation);
            host.Generation.ShouldBe(generation);
        }
    }

    private static WslDistributionPeerHost Host(Func<ProcessStartInfo> child) => new(
        SideName.Wsl,
        new PeerLaunch("Some-Distribution", "someone", "/opt/rotation/claude-code-account-rotation", 48212),
        child,
        Microsoft.Extensions.Logging.Abstractions.NullLogger<WslDistributionPeerHost>.Instance);

    private static async Task DisposeWithinAsync(WslDistributionPeerHost host)
    {
        var disposing = Task.Run(host.Dispose, TestContext.Current.CancellationToken);
        await Should.NotThrowAsync(() => disposing.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    private static ProcessStartInfo ShortLivedChild() => OperatingSystem.IsWindows()
        ? new ProcessStartInfo("cmd.exe", "/c exit 0") { UseShellExecute = false, CreateNoWindow = true }
        : new ProcessStartInfo("sleep", "0.05") { UseShellExecute = false };

    private static ProcessStartInfo LongLivedChild() => OperatingSystem.IsWindows()
        ? new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1 >nul") { UseShellExecute = false, CreateNoWindow = true }
        : new ProcessStartInfo("sleep", "60") { UseShellExecute = false };

    public static bool OnLinux => OperatingSystem.IsLinux();

    [Fact(SkipUnless = nameof(OnLinux), Skip = "The wrapper runs under /bin/sh")]
    public async Task TheWrapperKeepsThePreviousFollowerLogAndRefusesASymlink()
    {
        using (PreparedWrapper prepared = await PrepareWrapperAsync(TestContext.Current.CancellationToken))
        {
            const string Token = "should-not-be-logged";
            const string OneTimeCode = "one-time-code";
            JsonObject config = new()
            {
                ["appDataDirectory"] = prepared.AppData,
                ["refreshToken"] = Token,
                ["oneTimeCode"] = OneTimeCode,
            };
            await File.WriteAllTextAsync(prepared.ConfigPath, config.ToJsonString(), TestContext.Current.CancellationToken);
            await WriteSiblingBinaryAsync(prepared.Binary, "first line", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);

            WrapperRun first = await RunWrapperAsync(prepared.Wrapper, prepared.ConfigPath, TestContext.Current.CancellationToken);
            string logPath = Path.Combine(prepared.AppData, "follower.log");
            string firstLog = await File.ReadAllTextAsync(logPath, TestContext.Current.CancellationToken);

            first.ExitCode.ShouldBe(0);
            firstLog.ShouldBe("first line\n");
            firstLog.ShouldNotContain(Token);
            firstLog.ShouldNotContain(OneTimeCode);
            first.Output.ShouldNotContain(Token);
            first.Output.ShouldNotContain(OneTimeCode);
            (await File.ReadAllTextAsync(prepared.ArgvPath, TestContext.Current.CancellationToken))
                .ShouldBe("--port\n48212\n--config\n" + prepared.ConfigPath + "\n");

            await WriteSiblingBinaryAsync(prepared.Binary, "second line", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);
            WrapperRun second = await RunWrapperAsync(prepared.Wrapper, prepared.ConfigPath, TestContext.Current.CancellationToken);
            string secondLog = await File.ReadAllTextAsync(logPath, TestContext.Current.CancellationToken);

            second.ExitCode.ShouldBe(0);
            secondLog.ShouldBe("second line\n");
            (await File.ReadAllTextAsync(logPath + ".1", TestContext.Current.CancellationToken))
                .ShouldBe("first line\n");

            File.Delete(logPath);
            string secret = Path.Combine(prepared.Root, "secret");
            await File.WriteAllTextAsync(secret, "untouched\n", TestContext.Current.CancellationToken);
            File.CreateSymbolicLink(logPath, secret);
            int runsBefore = WitnessRuns(prepared.WitnessPath);
            await WriteSiblingBinaryAsync(prepared.Binary, "third line", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);
            WrapperRun refused = await RunWrapperAsync(prepared.Wrapper, prepared.ConfigPath, TestContext.Current.CancellationToken);

            refused.ExitCode.ShouldNotBe(0);
            refused.Output.ShouldBe("follower-log: refusing to follow a symlink at follower.log\n");
            (await File.ReadAllTextAsync(secret, TestContext.Current.CancellationToken)).ShouldBe("untouched\n");
            new FileInfo(logPath).LinkTarget.ShouldNotBeNull();
            WitnessRuns(prepared.WitnessPath).ShouldBe(runsBefore);
        }
    }

    [Fact(SkipUnless = nameof(OnLinux), Skip = "The wrapper runs under /bin/sh")]
    public async Task TheWrapperRunsTheNamedFollowerRatherThanASibling()
    {
        using (PreparedWrapper prepared = await PrepareWrapperAsync(TestContext.Current.CancellationToken))
        {
            string named = Path.Combine(prepared.Install, "custom follower");
            await WriteSiblingBinaryAsync(prepared.Binary, "wrong binary", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);
            await WriteSiblingBinaryAsync(named, "named binary", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);

            WrapperRun run = await RunWrapperAsync(prepared.Wrapper, prepared.ConfigPath, TestContext.Current.CancellationToken, named);

            run.ExitCode.ShouldBe(0);
            (await File.ReadAllTextAsync(Path.Combine(prepared.AppData, "follower.log"), TestContext.Current.CancellationToken))
                .ShouldBe("named binary\n");
            (await File.ReadAllTextAsync(prepared.ArgvPath, TestContext.Current.CancellationToken))
                .ShouldBe("--port\n48212\n--config\n" + prepared.ConfigPath + "\n");
        }
    }

    [Fact(SkipUnless = nameof(OnLinux), Skip = "The wrapper runs under /bin/sh")]
    public async Task AnOmittedOrNullAppDataDirectoryUsesThePlatformDefault()
    {
        using (PreparedWrapper prepared = await PrepareWrapperAsync(TestContext.Current.CancellationToken))
        {
            string xdg = Path.Combine(prepared.Root, "xdg");
            string home = Path.Combine(prepared.Root, "home");
            Directory.CreateDirectory(xdg);
            Directory.CreateDirectory(home);
            string binary = Path.Combine(prepared.Install, "claude-code-account-rotation");
            await WriteSiblingBinaryAsync(binary, "started", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);
            string logPath = Path.Combine(xdg, "claude-code-account-rotation", "follower.log");

            string?[] documents = ["{\"role\":\"follower\"}", "{\"appDataDirectory\":null}", "{\"appDataDirectory\":\"  \"}", null];
            foreach (string? document in documents)
            {
                if (document is null)
                {
                    File.Delete(prepared.ConfigPath);
                }
                else
                {
                    await File.WriteAllTextAsync(prepared.ConfigPath, document, TestContext.Current.CancellationToken);
                }

                WrapperRun run = await RunWrapperAsync(
                    prepared.Wrapper,
                    prepared.ConfigPath,
                    TestContext.Current.CancellationToken,
                    home: home,
                    xdgDataHome: xdg);

                run.ExitCode.ShouldBe(0);
                (await File.ReadAllTextAsync(logPath, TestContext.Current.CancellationToken)).ShouldBe("started\n");
                Directory.Exists(Path.Combine(home, ".local")).ShouldBeFalse();
            }
        }
    }

    [Fact(SkipUnless = nameof(OnLinux), Skip = "The wrapper runs under /bin/sh")]
    public async Task AnEscapedAppDataDirectoryIsDecoded()
    {
        using (PreparedWrapper prepared = await PrepareWrapperAsync(TestContext.Current.CancellationToken))
        {
            string appData = Path.Combine(prepared.Root, "app&data");
            string binary = Path.Combine(prepared.Install, "claude-code-account-rotation");
            await File.WriteAllTextAsync(
                prepared.ConfigPath,
                "{\"appDataDirectory\":\"" + appData.Replace("&", "\\u0026", StringComparison.Ordinal) + "\"}",
                TestContext.Current.CancellationToken);
            await WriteSiblingBinaryAsync(binary, "decoded", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);

            WrapperRun run = await RunWrapperAsync(prepared.Wrapper, prepared.ConfigPath, TestContext.Current.CancellationToken);

            run.ExitCode.ShouldBe(0);
            (await File.ReadAllTextAsync(Path.Combine(appData, "follower.log"), TestContext.Current.CancellationToken))
                .ShouldBe("decoded\n");
        }
    }

    [Fact(SkipUnless = nameof(OnLinux), Skip = "The wrapper runs under /bin/sh")]
    public async Task ASecondStartLeavesTheFirstLogsBytesInThePreviousFile()
    {
        using (PreparedWrapper prepared = await PrepareWrapperAsync(TestContext.Current.CancellationToken))
        {
            string logPath = Path.Combine(prepared.AppData, "follower.log");
            await WriteSiblingBinaryAsync(prepared.Binary, "first line", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);
            WrapperRun first = await RunWrapperAsync(prepared.Wrapper, prepared.ConfigPath, TestContext.Current.CancellationToken);

            first.ExitCode.ShouldBe(0);
            (await File.ReadAllTextAsync(logPath, TestContext.Current.CancellationToken)).ShouldBe("first line\n");

            await WriteSiblingBinaryAsync(prepared.Binary, "second line", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);
            WrapperRun second = await RunWrapperAsync(prepared.Wrapper, prepared.ConfigPath, TestContext.Current.CancellationToken);

            second.ExitCode.ShouldBe(0);
            second.Output.ShouldBe(string.Empty);
            (await File.ReadAllTextAsync(logPath, TestContext.Current.CancellationToken)).ShouldBe("second line\n");
            (await File.ReadAllTextAsync(logPath + ".1", TestContext.Current.CancellationToken)).ShouldBe("first line\n");
            File.Exists(logPath + ".2").ShouldBeFalse();
        }
    }

    [Fact(SkipUnless = nameof(OnLinux), Skip = "The wrapper runs under /bin/sh")]
    public async Task ShiftingDropsTheOldestOnceThePreviousChainIsFull()
    {
        using (PreparedWrapper prepared = await PrepareWrapperAsync(TestContext.Current.CancellationToken))
        {
            string logPath = Path.Combine(prepared.AppData, "follower.log");
            await File.WriteAllTextAsync(logPath, "gen0\n", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(logPath + ".1", "gen1\n", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(logPath + ".2", "gen2\n", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(logPath + ".3", "gen3\n", TestContext.Current.CancellationToken);
            await WriteSiblingBinaryAsync(prepared.Binary, "live", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);

            WrapperRun full = await RunWrapperAsync(prepared.Wrapper, prepared.ConfigPath, TestContext.Current.CancellationToken);

            full.ExitCode.ShouldBe(0);
            (await File.ReadAllTextAsync(logPath, TestContext.Current.CancellationToken)).ShouldBe("live\n");
            (await File.ReadAllTextAsync(logPath + ".1", TestContext.Current.CancellationToken)).ShouldBe("gen0\n");
            (await File.ReadAllTextAsync(logPath + ".2", TestContext.Current.CancellationToken)).ShouldBe("gen1\n");
            (await File.ReadAllTextAsync(logPath + ".3", TestContext.Current.CancellationToken)).ShouldBe("gen2\n");
            foreach (string path in Directory.GetFiles(prepared.AppData))
            {
                (await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).ShouldNotContain("gen3");
            }

            DeleteLogs(prepared.AppData);

            await File.WriteAllTextAsync(logPath, "current\n", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(logPath + ".1", "one\n", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(logPath + ".3", "three\n", TestContext.Current.CancellationToken);
            await WriteSiblingBinaryAsync(prepared.Binary, "fresh", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);

            WrapperRun hole = await RunWrapperAsync(prepared.Wrapper, prepared.ConfigPath, TestContext.Current.CancellationToken);

            hole.ExitCode.ShouldBe(0);
            (await File.ReadAllTextAsync(logPath, TestContext.Current.CancellationToken)).ShouldBe("fresh\n");
            (await File.ReadAllTextAsync(logPath + ".1", TestContext.Current.CancellationToken)).ShouldBe("current\n");
            (await File.ReadAllTextAsync(logPath + ".2", TestContext.Current.CancellationToken)).ShouldBe("one\n");
            File.Exists(logPath + ".3").ShouldBeFalse();
        }
    }

    [Fact(SkipUnless = nameof(OnLinux), Skip = "The wrapper runs under /bin/sh")]
    public async Task AnOversizedPreviousFileIsRemovedWhileTheLogJustRotatedRemains()
    {
        const int OneMebibyte = 1048576;
        using (PreparedWrapper prepared = await PrepareWrapperAsync(TestContext.Current.CancellationToken))
        {
            string logPath = Path.Combine(prepared.AppData, "follower.log");
            byte[] justEnded = new byte[OneMebibyte + 1];
            Array.Fill(justEnded, (byte)'J');
            byte[] oversized = new byte[OneMebibyte + 1];
            Array.Fill(oversized, (byte)'Q');
            await File.WriteAllBytesAsync(logPath, justEnded, TestContext.Current.CancellationToken);
            await File.WriteAllBytesAsync(logPath + ".2", oversized, TestContext.Current.CancellationToken);
            await WriteSiblingBinaryAsync(prepared.Binary, "live", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);

            WrapperRun kept = await RunWrapperAsync(prepared.Wrapper, prepared.ConfigPath, TestContext.Current.CancellationToken);

            kept.ExitCode.ShouldBe(0);
            (await File.ReadAllTextAsync(logPath, TestContext.Current.CancellationToken)).ShouldBe("live\n");
            byte[] rotated = await File.ReadAllBytesAsync(logPath + ".1", TestContext.Current.CancellationToken);
            rotated.AsSpan().SequenceEqual(justEnded).ShouldBeTrue();
            File.Exists(logPath + ".2").ShouldBeFalse();
            File.Exists(logPath + ".3").ShouldBeFalse();

            DeleteLogs(prepared.AppData);

            await File.WriteAllTextAsync(logPath, "just-ended\n", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(logPath + ".1", "middle\n", TestContext.Current.CancellationToken);
            await File.WriteAllBytesAsync(logPath + ".2", oversized, TestContext.Current.CancellationToken);
            await WriteSiblingBinaryAsync(prepared.Binary, "again", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);

            WrapperRun partial = await RunWrapperAsync(prepared.Wrapper, prepared.ConfigPath, TestContext.Current.CancellationToken);

            partial.ExitCode.ShouldBe(0);
            (await File.ReadAllTextAsync(logPath, TestContext.Current.CancellationToken)).ShouldBe("again\n");
            (await File.ReadAllTextAsync(logPath + ".1", TestContext.Current.CancellationToken)).ShouldBe("just-ended\n");
            (await File.ReadAllTextAsync(logPath + ".2", TestContext.Current.CancellationToken)).ShouldBe("middle\n");
            File.Exists(logPath + ".3").ShouldBeFalse();

            DeleteLogs(prepared.AppData);

            byte[] oneByte = [(byte)'Z'];
            byte[] underTheCap = new byte[OneMebibyte - 1];
            Array.Fill(underTheCap, (byte)'A');
            await File.WriteAllBytesAsync(logPath + ".1", oneByte, TestContext.Current.CancellationToken);
            await File.WriteAllBytesAsync(logPath + ".2", underTheCap, TestContext.Current.CancellationToken);
            await WriteSiblingBinaryAsync(prepared.Binary, "at-cap", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);

            WrapperRun atCap = await RunWrapperAsync(prepared.Wrapper, prepared.ConfigPath, TestContext.Current.CancellationToken);

            atCap.ExitCode.ShouldBe(0);
            (await File.ReadAllBytesAsync(logPath + ".1", TestContext.Current.CancellationToken)).AsSpan().SequenceEqual(oneByte).ShouldBeTrue();
            (await File.ReadAllBytesAsync(logPath + ".2", TestContext.Current.CancellationToken)).AsSpan().SequenceEqual(underTheCap).ShouldBeTrue();

            DeleteLogs(prepared.AppData);

            byte[] oneByteOver = new byte[OneMebibyte];
            Array.Fill(oneByteOver, (byte)'B');
            await File.WriteAllBytesAsync(logPath + ".1", oneByte, TestContext.Current.CancellationToken);
            await File.WriteAllBytesAsync(logPath + ".2", oneByteOver, TestContext.Current.CancellationToken);
            await WriteSiblingBinaryAsync(prepared.Binary, "over-cap", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);

            WrapperRun overCap = await RunWrapperAsync(prepared.Wrapper, prepared.ConfigPath, TestContext.Current.CancellationToken);

            overCap.ExitCode.ShouldBe(0);
            (await File.ReadAllBytesAsync(logPath + ".1", TestContext.Current.CancellationToken)).AsSpan().SequenceEqual(oneByte).ShouldBeTrue();
            File.Exists(logPath + ".2").ShouldBeFalse();
            File.Exists(logPath + ".3").ShouldBeFalse();
        }
    }

    [Fact(SkipUnless = nameof(OnLinux), Skip = "The wrapper runs under /bin/sh")]
    public async Task ASymlinkAtFollowerLogOrAPreviousGenerationIsRefused()
    {
        using (PreparedWrapper prepared = await PrepareWrapperAsync(TestContext.Current.CancellationToken))
        {
            await File.WriteAllTextAsync(prepared.WitnessPath, string.Empty, TestContext.Current.CancellationToken);
            await WriteSiblingBinaryAsync(prepared.Binary, "should-not-run", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);
            foreach (string name in _logNames)
            {
                DeleteLogs(prepared.AppData);

                string secret = Path.Combine(prepared.Root, "secret");
                await File.WriteAllTextAsync(secret, "untouched\n", TestContext.Current.CancellationToken);
                string linkPath = Path.Combine(prepared.AppData, name);
                if (name != "follower.log")
                {
                    await File.WriteAllTextAsync(Path.Combine(prepared.AppData, "follower.log"), "would-rotate\n", TestContext.Current.CancellationToken);
                }

                File.CreateSymbolicLink(linkPath, secret);
                int runsBefore = WitnessRuns(prepared.WitnessPath);
                WrapperRun refused = await RunWrapperAsync(prepared.Wrapper, prepared.ConfigPath, TestContext.Current.CancellationToken);

                refused.ExitCode.ShouldNotBe(0);
                refused.Output.ShouldBe("follower-log: refusing to follow a symlink at " + name + "\n");
                refused.Output.ShouldNotContain(prepared.Root);
                (await File.ReadAllTextAsync(secret, TestContext.Current.CancellationToken)).ShouldBe("untouched\n");
                new FileInfo(linkPath).LinkTarget.ShouldNotBeNull();
                WitnessRuns(prepared.WitnessPath).ShouldBe(runsBefore);
                if (name != "follower.log")
                {
                    (await File.ReadAllTextAsync(Path.Combine(prepared.AppData, "follower.log"), TestContext.Current.CancellationToken))
                        .ShouldBe("would-rotate\n");
                }
            }
        }
    }

    [Fact(SkipUnless = nameof(OnLinux), Skip = "The wrapper runs under /bin/sh")]
    public async Task ALiveFollowerKeepsItsLogAndADeadLockIsTaken()
    {
        using PreparedWrapper prepared = await PrepareWrapperAsync(TestContext.Current.CancellationToken);
        Process? holding = null;
        try
        {
            string logPath = Path.Combine(prepared.AppData, "follower.log");
            string lockPid = Path.Combine(prepared.AppData, "follower.lock", "pid");
            await WriteHoldingBinaryAsync(prepared.Binary, prepared.WitnessPath, TestContext.Current.CancellationToken);
            holding = StartWrapper(prepared.Wrapper, prepared.ConfigPath);
            await WaitUntilFileContainsAsync(logPath, "held\n", TestContext.Current.CancellationToken);

            string pid = (await File.ReadAllTextAsync(lockPid, TestContext.Current.CancellationToken)).Trim();
            pid.ShouldBe(holding.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            int runsWhileHeld = WitnessRuns(prepared.WitnessPath);

            WrapperRun second = await RunWrapperAsync(prepared.Wrapper, prepared.ConfigPath, TestContext.Current.CancellationToken);

            second.ExitCode.ShouldNotBe(0);
            second.Output.ShouldBe("follower-log: a follower is already running\n");
            second.Output.ShouldNotContain(prepared.Root);
            (await File.ReadAllTextAsync(logPath, TestContext.Current.CancellationToken)).ShouldBe("held\n");
            File.Exists(logPath + ".1").ShouldBeFalse();
            WitnessRuns(prepared.WitnessPath).ShouldBe(runsWhileHeld);

            holding.Kill(entireProcessTree: true);
            await holding.WaitForExitAsync(TestContext.Current.CancellationToken);
            holding.Dispose();
            holding = null;

            await WriteSiblingBinaryAsync(prepared.Binary, "next", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);
            WrapperRun afterExit = await RunWrapperAsync(prepared.Wrapper, prepared.ConfigPath, TestContext.Current.CancellationToken);

            afterExit.ExitCode.ShouldBe(0);
            (await File.ReadAllTextAsync(logPath, TestContext.Current.CancellationToken)).ShouldBe("next\n");
            (await File.ReadAllTextAsync(logPath + ".1", TestContext.Current.CancellationToken)).ShouldBe("held\n");
        }
        finally
        {
            if (holding is not null)
            {
                try
                {
                    if (!holding.HasExited)
                    {
                        holding.Kill(entireProcessTree: true);
                    }
                }
                catch (InvalidOperationException exception)
                {
                    _ = exception;
                }

                holding.Dispose();
            }
        }
    }

    [UnsupportedOSPlatform("windows")]
    [Fact(SkipUnless = nameof(OnLinux), Skip = "The wrapper runs under /bin/sh")]
    public async Task AMkdirThatReportsSuccessOnAHeldLockDoesNotTakeIt()
    {
        using (PreparedWrapper prepared = await PrepareWrapperAsync(TestContext.Current.CancellationToken))
        {
            string lockDirectory = Path.Combine(prepared.AppData, "follower.lock");
            string lockPid = Path.Combine(lockDirectory, "pid");
            string holder = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Directory.CreateDirectory(lockDirectory);
            await File.WriteAllTextAsync(lockPid, holder + "\n", TestContext.Current.CancellationToken);
            string racyBin = Path.Combine(prepared.Root, "racy-bin");
            Directory.CreateDirectory(racyBin);
            string racyMkdir = Path.Combine(racyBin, "mkdir");
            await File.WriteAllTextAsync(racyMkdir, "#!/bin/sh\n/bin/mkdir \"$@\" 2>/dev/null\nexit 0\n", TestContext.Current.CancellationToken);
            File.SetUnixFileMode(racyMkdir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await WriteSiblingBinaryAsync(prepared.Binary, "second", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);

            WrapperRun second = await RunWrapperAsync(prepared.Wrapper, prepared.ConfigPath, TestContext.Current.CancellationToken, pathPrefix: racyBin);

            second.ExitCode.ShouldNotBe(0);
            second.Output.ShouldBe("follower-log: a follower is already running\n");
            (await File.ReadAllTextAsync(lockPid, TestContext.Current.CancellationToken)).Trim().ShouldBe(holder);
            File.Exists(prepared.WitnessPath).ShouldBeFalse();
        }
    }

    [UnsupportedOSPlatform("windows")]
    [Fact(SkipUnless = nameof(OnLinux), Skip = "The wrapper runs under /bin/sh")]
    public async Task WrapperPrefersTheLinuxArm64SiblingWhenUnameReportsAarch64()
    {
        using (PreparedWrapper prepared = await PrepareWrapperAsync(TestContext.Current.CancellationToken))
        {
            string x64Binary = Path.Combine(prepared.Install, "claude-code-account-rotation-linux-x64");
            string arm64Binary = Path.Combine(prepared.Install, "claude-code-account-rotation-linux-arm64");
            string fakeBin = Path.Combine(prepared.Root, "fake-bin");
            Directory.CreateDirectory(fakeBin);
            string fakeUname = Path.Combine(fakeBin, "uname");
            await WriteScriptAsync(fakeUname, ["printf '%s\\n' aarch64"], TestContext.Current.CancellationToken);
            await WriteSiblingBinaryAsync(x64Binary, "x64-binary", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);
            await WriteSiblingBinaryAsync(arm64Binary, "arm64-binary", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);

            WrapperRun run = await RunWrapperAsync(prepared.Wrapper, prepared.ConfigPath, TestContext.Current.CancellationToken, pathPrefix: fakeBin);

            run.ExitCode.ShouldBe(0);
            string log = await File.ReadAllTextAsync(Path.Combine(prepared.AppData, "follower.log"), TestContext.Current.CancellationToken);
            log.ShouldContain("arm64-binary");
            log.ShouldNotContain("x64-binary");
        }
    }

    [UnsupportedOSPlatform("windows")]
    [Fact(SkipUnless = nameof(OnLinux), Skip = "The wrapper runs under /bin/sh")]
    public async Task WrapperFallsBackToNeutralBinaryInsteadOfWrongArchitectureSibling()
    {
        using (PreparedWrapper prepared = await PrepareWrapperAsync(TestContext.Current.CancellationToken))
        {
            string x64Binary = Path.Combine(prepared.Install, "claude-code-account-rotation-linux-x64");
            string neutralBinary = Path.Combine(prepared.Install, "claude-code-account-rotation");
            string fakeBin = Path.Combine(prepared.Root, "fake-bin");
            Directory.CreateDirectory(fakeBin);
            string fakeUname = Path.Combine(fakeBin, "uname");
            await WriteScriptAsync(fakeUname, ["printf '%s\\n' aarch64"], TestContext.Current.CancellationToken);
            await WriteSiblingBinaryAsync(x64Binary, "x64-binary", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);
            await WriteSiblingBinaryAsync(neutralBinary, "neutral-binary", prepared.ArgvPath, prepared.WitnessPath, TestContext.Current.CancellationToken);

            WrapperRun run = await RunWrapperAsync(prepared.Wrapper, prepared.ConfigPath, TestContext.Current.CancellationToken, pathPrefix: fakeBin);

            run.ExitCode.ShouldBe(0);
            string log = await File.ReadAllTextAsync(Path.Combine(prepared.AppData, "follower.log"), TestContext.Current.CancellationToken);
            log.ShouldContain("neutral-binary");
            log.ShouldNotContain("x64-binary");
        }
    }

    private static readonly string[] _logNames = ["follower.log", "follower.log.1", "follower.log.2", "follower.log.3"];

    private sealed record PreparedWrapper(
        string Root,
        string AppData,
        string Wrapper,
        string Binary,
        string ArgvPath,
        string WitnessPath,
        string ConfigPath) : IDisposable
    {
        public string Install => Path.GetDirectoryName(Wrapper)!;

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private static async Task<PreparedWrapper> PrepareWrapperAsync(CancellationToken cancellationToken)
    {
        string root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string install = Path.Combine(root, "install");
        string appData = Path.Combine(root, "appdata");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(appData);
        string wrapper = Path.Combine(install, "claude-code-account-rotation-follower-log");
        File.Copy(WrapperSource(), wrapper);
        string binary = Path.Combine(install, HostLinuxBinaryName());
        string argvPath = Path.Combine(root, "argv");
        string witnessPath = Path.Combine(root, "witness");
        string configPath = Path.Combine(root, "follower.json");
        await File.WriteAllTextAsync(
            configPath,
            "{\"appDataDirectory\":\"" + appData + "\"}",
            cancellationToken);
        return new PreparedWrapper(root, appData, wrapper, binary, argvPath, witnessPath, configPath);
    }

    private static string HostLinuxBinaryName() =>
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? "claude-code-account-rotation-linux-arm64"
            : "claude-code-account-rotation-linux-x64";

    private static void DeleteLogs(string appData)
    {
        foreach (string name in _logNames)
        {
            File.Delete(Path.Combine(appData, name));
        }
    }

    private static int WitnessRuns(string witnessPath) =>
        File.ReadAllText(witnessPath).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;

    private static Task WriteHoldingBinaryAsync(string path, string witnessPath, CancellationToken cancellationToken) =>
        WriteScriptAsync(
            path,
            [
                "printf '%s\\n' ran >> " + QuoteForSh(witnessPath),
                "printf '%s\\n' held",
                "exec sleep 300",
            ],
            cancellationToken);

    private static async Task WriteScriptAsync(string path, string[] commands, CancellationToken cancellationToken)
    {
        string script = string.Join('\n', ["#!/bin/sh", .. commands, ""]);
        await File.WriteAllTextAsync(path, script, cancellationToken);
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static ProcessStartInfo WrapperStartInfo(string wrapper, string configPath, string? follower = null)
    {
        ProcessStartInfo start = new("/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(wrapper)!,
        };
        start.ArgumentList.Add(wrapper);
        if (follower is not null)
        {
            start.ArgumentList.Add("--follower");
            start.ArgumentList.Add(follower);
        }

        start.ArgumentList.Add("--port");
        start.ArgumentList.Add("48212");
        start.ArgumentList.Add("--config");
        start.ArgumentList.Add(configPath);
        return start;
    }

    private static Process StartWrapper(string wrapper, string configPath)
    {
        Process process = Process.Start(WrapperStartInfo(wrapper, configPath)) ?? throw new InvalidOperationException("/bin/sh did not start");
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        return process;
    }

    private static async Task WaitUntilFileContainsAsync(string path, string text, CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        while (started.Elapsed < TimeSpan.FromSeconds(5))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(path))
            {
                string body = await File.ReadAllTextAsync(path, cancellationToken);
                if (body.Contains(text, StringComparison.Ordinal))
                {
                    return;
                }
            }

            await Task.Delay(50, cancellationToken);
        }

        throw new TimeoutException("the follower log did not contain the expected line");
    }

    private static Task WriteSiblingBinaryAsync(string path, string line, string argvPath, string witnessPath, CancellationToken cancellationToken) =>
        WriteScriptAsync(
            path,
            [
                "printf '%s\\n' \"$@\" > " + QuoteForSh(argvPath),
                "printf '%s\\n' ran >> " + QuoteForSh(witnessPath),
                "printf '%s\\n' " + QuoteForSh(line),
            ],
            cancellationToken);

    private static async Task<WrapperRun> RunWrapperAsync(
        string wrapper,
        string configPath,
        CancellationToken cancellationToken,
        string? follower = null,
        string? home = null,
        string? xdgDataHome = null,
        string? pathPrefix = null)
    {
        ProcessStartInfo start = WrapperStartInfo(wrapper, configPath, follower);
        if (pathPrefix is not null)
        {
            start.Environment["PATH"] = pathPrefix + ":" + Environment.GetEnvironmentVariable("PATH");
        }

        if (home is not null)
        {
            start.Environment["HOME"] = home;
        }

        if (xdgDataHome is not null)
        {
            start.Environment["XDG_DATA_HOME"] = xdgDataHome;
        }

        using Process process = Process.Start(start) ?? throw new InvalidOperationException("/bin/sh did not start");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return new WrapperRun(process.ExitCode, await stdout + await stderr);
    }

    private static string WrapperSource()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            string candidate = Path.Combine(directory.FullName, "src", "ClaudeCodeAccountRotation.App", "follower-log");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("follower-log is not in the source tree above the test assembly");
    }

    private static string QuoteForSh(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private readonly record struct WrapperRun(int ExitCode, string Output);

    private sealed class StubInstance : Core.Peers.IPeerRotationInstance
    {
        public SideName Side => SideName.Wsl;

        public Task<Core.Result<Core.Peers.PeerDashboard, string>> ReadDashboardAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Core.Result<Core.Peers.ImportAnswer, string>> ImportAsync(Core.Peers.ImportRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Core.Result<Core.Peers.ImportResult, string>> CommitImportAsync(Core.Identity.AccountEmail email, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Core.Result<Core.Unit, string>> AbortImportAsync(Core.Identity.AccountEmail email, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Core.Result<Core.Peers.ImportStatus, string>> ImportStatusAsync(Core.Identity.AccountEmail email, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Core.Result<string, string>> ShutdownAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Core.Result<Core.Peers.LogOutAnswer, string>> LogOutAsync(Core.Identity.AccountEmail email, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Core.Result<Core.Peers.PeerUsageRead, string>> ReadUsageAsync(Core.Identity.AccountEmail email, Core.Identity.RefreshTokenFingerprint? expected, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
