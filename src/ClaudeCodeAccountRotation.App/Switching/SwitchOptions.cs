using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Switching;

/// <summary>The paths and bounds a switch runs under; bound from the configuration.</summary>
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
    /// <summary>
    /// Where a credential nobody may promote and nobody may delete is kept. One
    /// statement of the path, because two things write into it now.
    /// </summary>
    public string QuarantineDirectory => Path.Combine(Path.GetFullPath(AppDataDirectory), "quarantine");

    /// <summary>
    /// The escape hatch's own corner of it. Separate from the duplicate-lineage
    /// quarantine beside it because the two mean different things: a duplicate
    /// lineage is one refresh token in two files, which blocks every switch
    /// until the operator resolves it, while a superseded family is a second,
    /// <i>distinct</i> family the operator deliberately created and has already
    /// been told about. It is kept, named and never cleared automatically, but
    /// it does not stop the machine.
    /// </summary>
    public string SupersededQuarantineDirectory => Path.Combine(QuarantineDirectory, "superseded");

    public string SupersededDirectoryFor(string slotPath, RefreshTokenFingerprint fingerprint) => Path.Combine(
        SupersededQuarantineDirectory,
        SessionFamilyStore.SlotKey(ProfilesRoot, slotPath) + "-" + fingerprint.Sha256Hex[..12]);
}

/// <summary>
/// The crash-injection hook, bound from <c>CCAR_FAIL_AFTER_STEP</c> and never
/// from the configuration file, so it is not a knob the product ships.
/// <para>
/// The value names one <see cref="ImportStep"/> and when to die at it:
/// <c>Swapped</c> kills the process immediately after that step's journal
/// write, and <c>Swapped:before-journal</c> kills it between the disk mutation
/// and the journal write. The second is the torn case that matters — the live
/// file already holds the incoming pair while the journal still reads
/// <c>Exported</c> — and it is exercised rather than merely written down.
/// </para>
/// <para>
/// The kill is <see cref="System.Diagnostics.Process.Kill()"/> of this process:
/// no unwinding, no <c>finally</c>, no flush. A simulated abort would leave the
/// `finally` blocks that release the lock and delete the staging file running,
/// which is exactly the code a real crash skips.
/// </para>
/// </summary>
internal static class CrashInjection
{
    public const string EnvironmentVariableName = "CCAR_FAIL_AFTER_STEP";

    /// <summary>
    /// The export-gate injection, bound from <c>CCAR_CORRUPT_EXPORT_BEFORE_GATE</c>
    /// and, like the step hook, never from the configuration file.
    /// <para>
    /// It overwrites the exported file between the follower's <c>Exported</c>
    /// answer and the leader's native read, which is the one window the gate
    /// exists to cover and the one window no external script can hit
    /// deterministically: the two events are a single round trip apart. The
    /// acceptance needs a corruption that lands there every time, not
    /// sometimes, so the hook lives where the window is.
    /// </para>
    /// </summary>
    public const string CorruptExportEnvironmentVariableName = "CCAR_CORRUPT_EXPORT_BEFORE_GATE";

    /// <summary>Truncates the export so the leader's native read cannot make a pair of it.</summary>
    public static void CorruptIfConfigured(bool configured, string exportPath)
    {
        if (configured && File.Exists(exportPath))
        {
            File.WriteAllText(exportPath, "{\"claudeAiOauth\":{\"refre");
        }
    }

    /// <summary>Kills this process when <paramref name="configured"/> names this follower step and timing.</summary>
    public static void KillIfConfigured(string? configured, ImportStep step, bool beforeJournal) =>
        KillIfConfigured(configured, step.ToString(), beforeJournal);

    /// <summary>
    /// The same hook for the leader's coordinator. One environment variable
    /// serves both processes because the two step vocabularies share no name
    /// and the leader and the follower are separate launches with separate
    /// environments; the acceptance sets it on whichever one it means to kill.
    /// </summary>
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

/// <summary>What a stale-identity repair pass found.</summary>
internal enum IdentityRepair
{
    /// <summary>The state file names the live pair's recorded owner, or there is no record to judge by.</summary>
    NotNeeded,

    /// <summary>A session had written an older block back; the owner's block was patched in again.</summary>
    Repatched,

    /// <summary>A credential mutation was in progress; nothing was read or written.</summary>
    Busy,

    /// <summary>The state file is stale but the owner's block is not on disk to restore it from.</summary>
    NoProfileBlock,
}

/// <summary>What startup or pre-plan reconciliation found and did.</summary>
internal sealed record ReconciliationReport(
    IReadOnlyList<string> Quarantined,
    string JournalOutcome,
    bool SwitchingBlocked,
    string? Banner);
