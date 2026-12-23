using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Adapters;

public sealed class ProcessActiveClaudeSessionDetectorTests
{
    [Fact]
    public async Task LinuxProcProcessListerReadsNumericPidDirectoriesParentPidAndFiltersHelpers()
    {
        string fakeProc = Path.Combine(Path.GetTempPath(), "ccar-proc-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(fakeProc, "101"));
            await File.WriteAllTextAsync(Path.Combine(fakeProc, "101", "comm"), "claude\n", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(fakeProc, "101", "cmdline"), "claude\0--print\0hello\0", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(fakeProc, "101", "status"), "Name:\tclaude\nPPid:\t1\n", TestContext.Current.CancellationToken);

            Directory.CreateDirectory(Path.Combine(fakeProc, "102"));
            await File.WriteAllTextAsync(Path.Combine(fakeProc, "102", "comm"), "claude\n", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(fakeProc, "102", "cmdline"), "claude\0auth\0status\0", TestContext.Current.CancellationToken);

            Directory.CreateDirectory(Path.Combine(fakeProc, "103"));
            await File.WriteAllTextAsync(Path.Combine(fakeProc, "103", "comm"), "claude\n", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(fakeProc, "103", "cmdline"), "claude\0" + string.Join('\0', ClaudeCliUsageReader.Arguments) + "\0", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(fakeProc, "103", "status"), "Name:\tclaude\nPPid:\t9999\n", TestContext.Current.CancellationToken);

            Directory.CreateDirectory(Path.Combine(fakeProc, "self"));

            ProcessActiveClaudeSessionDetector detector = new(
                ProcessActiveClaudeSessionDetector.LinuxProcProcessLister(fakeProc),
                static () => 9999,
                NullLogger<ProcessActiveClaudeSessionDetector>.Instance);

            ActiveClaudeSessionsSnapshot snapshot = await detector.DetectAsync(TestContext.Current.CancellationToken);

            snapshot.ProbeError.ShouldBeNull();
            snapshot.Count.ShouldBe(1);
            snapshot.Sessions[0].ProcessId.ShouldBe(101);
            snapshot.Sessions[0].ProcessName.ShouldBe("claude");
        }
        finally
        {
            if (Directory.Exists(fakeProc))
            {
                Directory.Delete(fakeProc, recursive: true);
            }
        }
    }

    [Fact]
    public async Task FailsOpenWithProbeErrorWhenProcessListerFails()
    {
        ProcessActiveClaudeSessionDetector detector = new(
            static _ => Task.FromResult(Result<IReadOnlyList<ProcessEntry>, string>.Failure("access denied")),
            static () => 1,
            NullLogger<ProcessActiveClaudeSessionDetector>.Instance);

        ActiveClaudeSessionsSnapshot snapshot = await detector.DetectAsync(TestContext.Current.CancellationToken);

        snapshot.HasActiveSessions.ShouldBeFalse();
        snapshot.ProbeError.ShouldBe("access denied");
    }
}
