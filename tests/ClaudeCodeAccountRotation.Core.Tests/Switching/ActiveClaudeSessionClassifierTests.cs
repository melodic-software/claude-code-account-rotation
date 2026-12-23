using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.Core.Tests.Switching;

public sealed class ActiveClaudeSessionClassifierTests
{
    [Fact]
    public void FindsRunningClaudeBinariesAndNodeCliSessions()
    {
        ProcessDescriptor[] processes =
        [
            new(100, 1, "claude", "claude -p \"fix bug\""),
            new(101, 1, "claude.exe", "\"C:\\tools\\claude.exe\" --resume"),
            new(102, 1, "node", "node /usr/local/lib/node_modules/@anthropic-ai/claude-code/cli.js --print"),
            new(103, 1, "node.exe", "node.exe C:\\npm\\claude-code\\cli.js"),
            new(104, 1, "zsh", "/usr/bin/zsh"),
        ];

        IReadOnlyList<ActiveClaudeSession> active = ActiveClaudeSessionClassifier.FindActiveSessions(processes, currentProcessId: 999);

        active.Select(static s => s.ProcessId).ShouldBe([100, 101, 102, 103]);
    }

    [Fact]
    public void KeepsRealSessionsWhoseArgumentsMentionThisToolName()
    {
        ProcessDescriptor[] processes =
        [
            new(201, 1, "claude", "claude -p \"Review claude-code-account-rotation\""),
            new(202, 1, "claude", "claude --add-dir ./claude-code-account-rotation"),
            new(203, 1, "claude-code-account-rotation", "claude-code-account-rotation --open"),
        ];

        IReadOnlyList<ActiveClaudeSession> active = ActiveClaudeSessionClassifier.FindActiveSessions(processes, currentProcessId: 999);

        active.Select(static s => s.ProcessId).ShouldBe([201, 202]);
    }

    [Fact]
    public void ExcludesSelfChildrenSafeModeUsageReadsAndEphemeralHelperCommands()
    {
        ProcessDescriptor[] processes =
        [
            new(500, 1, "claude", "claude"),
            new(501, 500, "claude", "claude -p --safe-mode"),
            new(502, 1, "claude", "claude auth status --json"),
            new(503, 1, "claude", "claude setup-token"),
            new(504, 1, "claude.exe", "claude.exe remote-control --headless"),
            new(505, 1, "claude", "claude --version"),
            new(506, 1, "node", "node /opt/claude-code/cli.js auth login"),
            new(507, 1, "claude", "claude -p --safe-mode --no-session-persistence --input-format stream-json --output-format stream-json"),
            new(508, 1, "claude", "claude --dangerously-skip-permissions"),
        ];

        IReadOnlyList<ActiveClaudeSession> active = ActiveClaudeSessionClassifier.FindActiveSessions(processes, currentProcessId: 500);

        active.Count.ShouldBe(1);
        active[0].ProcessId.ShouldBe(508);
        active[0].ProcessName.ShouldBe("claude");
    }

    [Fact]
    public void ExcludesWindowsClaudeDesktopMainAndElectronSubprocesses()
    {
        ProcessDescriptor[] processes =
        [
            new(601, 1, "claude.exe", "\"D:\\Apps\\AnthropicClaude\\app-0.9.0\\claude.exe\""),
            new(602, 601, "claude.exe", "\"D:\\Apps\\AnthropicClaude\\app-0.9.0\\claude.exe\" --type=renderer"),
            new(603, 601, "claude.exe", "\"C:\\Program Files\\WindowsApps\\Claude_1.0\\claude.exe\" --type=gpu-process"),
            new(604, 1, "claude.exe", "\"C:\\Program Files\\WindowsApps\\Claude_1.0\\claude.exe\""),
            new(605, 1, "claude.exe", "\"C:\\tools\\claude.exe\" --type=utility"),
            new(606, 1, "claude.exe", "\"C:\\tools\\claude.exe\" -p \"run task\""),
        ];

        IReadOnlyList<ActiveClaudeSession> active = ActiveClaudeSessionClassifier.FindActiveSessions(processes, currentProcessId: 999);

        active.Count.ShouldBe(1);
        active[0].ProcessId.ShouldBe(606);
    }
}
