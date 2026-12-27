namespace ClaudeCodeAccountRotation.App.Configuration;

internal static class CliSubcommands
{
    public const string SnapshotRedacted = "snapshot-redacted";

    public static bool IsSubcommand(string arg) => arg is
        "status" or "refresh" or "plan" or "rotate-ci" or "diagnostics" or "mcp" or SnapshotRedacted;
}
