using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed record SwitchOptions(
    string LiveConfigDirectory,
    string StateFilePath,
    string ProfilesRoot,
    string AppDataDirectory,
    TimeSpan RefreshLockWaitBound,
    TimeSpan MutationGateTimeout,
    string? Mailbox = null,
    string? FailAfterStep = null,
    bool CorruptExportBeforeGate = false)
{
    public string QuarantineDirectory => Path.Combine(Path.GetFullPath(AppDataDirectory), "quarantine");

    public string SupersededQuarantineDirectory => Path.Combine(QuarantineDirectory, "superseded");

    public string SupersededDirectoryFor(string slotPath, RefreshTokenFingerprint fingerprint) => Path.Combine(
        SupersededQuarantineDirectory,
        SessionFamilyStore.SlotKey(ProfilesRoot, slotPath) + "-" + fingerprint.Sha256Hex[..12]);
}

internal static class CrashInjection
{
    public const string EnvironmentVariableName = "CCAR_FAIL_AFTER_STEP";

    public const string CorruptExportEnvironmentVariableName = "CCAR_CORRUPT_EXPORT_BEFORE_GATE";

    public static void CorruptIfConfigured(bool configured, string exportPath)
    {
        if (configured && File.Exists(exportPath))
        {
            File.WriteAllText(exportPath, "{\"claudeAiOauth\":{\"refre");
        }
    }

    public static void KillIfConfigured(string? configured, ImportStep step, bool beforeJournal) =>
        KillIfConfigured(configured, step.ToString(), beforeJournal);

    public static void KillIfConfigured(string? configured, WslSwitchStep step, bool beforeJournal) =>
        KillIfConfigured(configured, step.ToString(), beforeJournal);

    private static void KillIfConfigured(string? configured, string step, bool beforeJournal)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return;
        }

        string wanted = step + (beforeJournal ? ":before-journal" : string.Empty);
        if (!string.Equals(configured.Trim(), wanted, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        using var self = System.Diagnostics.Process.GetCurrentProcess();
        self.Kill();
        // Kill is asynchronous; block so no further step ever runs here:
        // https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.process.kill
        self.WaitForExit();
    }
}

internal enum IdentityRepair
{
    NotNeeded,

    Repatched,

    Busy,

    NoProfileBlock,
}

internal sealed record ReconciliationReport(
    IReadOnlyList<string> Quarantined,
    string JournalOutcome,
    bool SwitchingBlocked,
    string? Banner);
