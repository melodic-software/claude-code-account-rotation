using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed record ImportReconciliation(bool Imported, AccountEmail? Outgoing, string Outcome);

internal sealed partial class ImportReconciler
{
    private readonly StagedImportCredentialPairStore _pairs;
    private readonly ImportJournal _journal;
    private readonly ClaudeStateFile _stateFile;
    private readonly string _liveOwnerPath;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ImportReconciler> _logger;

    public ImportReconciler(
        SwitchOptions options,
        StagedImportCredentialPairStore pairs,
        ImportJournal journal,
        ClaudeStateFile stateFile,
        TimeProvider timeProvider,
        ILogger<ImportReconciler> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(pairs);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(stateFile);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _pairs = pairs;
        _journal = journal;
        _stateFile = stateFile;
        _liveOwnerPath = LiveOwnerRecord.PathUnder(options.AppDataDirectory);
        _timeProvider = timeProvider;
        _logger = logger;
    }

    internal static async Task<bool> SwapHasHappenedAsync(
        ImportJournalEntry entry,
        StagedImportCredentialPairStore pairs,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(pairs);
        if (entry.StepReached is ImportStep.Planned or ImportStep.Staged)
        {
            return false;
        }

        if (entry.StepReached != ImportStep.Exported)
        {
            return true;
        }

        // A crash after the swap can leave the journal at Exported, where an unwind would delete the only outgoing pair:
        // https://github.com/melodic-software/claude-code-account-rotation/blob/a04e934036cf31df26fbe8e38bd8a7412f4e11b4/docs/topics/cross-os-rotation/design/design-resolution.md#93-crash-matrix
        if (entry.IsRelease)
        {
            return !File.Exists(pairs.LivePath) || await pairs.LiveIsLoggedOutAsync(cancellationToken);
        }

        if (File.Exists(pairs.StagingPath))
        {
            return false;
        }

        CredentialPair? live = await pairs.ReadLiveAsync(cancellationToken);
        return live is not null && live.Fingerprint != entry.OutgoingFingerprint;
    }

    public async Task<ImportReconciliation> ReconcileAsync(CancellationToken cancellationToken)
    {
        ImportJournalEntry? entry = await _journal.ReadOpenAsync(cancellationToken);
        if (entry is null)
        {
            return new ImportReconciliation(false, null, "no import journal; nothing was in flight");
        }

        if (!await SwapHasHappenedAsync(entry, _pairs, cancellationToken))
        {
            return await UnwindAsync(entry);
        }

        ImportStep from = entry.StepReached == ImportStep.Exported ? ImportStep.Swapped : entry.StepReached;
        await FollowerImport.FinishAsync(
            entry,
            _journal,
            _stateFile,
            _pairs,
            _liveOwnerPath,
            failAfterStep: null,
            _timeProvider,
            from,
            cancellationToken);
        LogContinued(entry.Subject.Value, entry.StepReached);
        return new ImportReconciliation(true, entry.Outgoing, "the swap had already happened at " + entry.StepReached + "; F6 to F8 were finished");
    }

    private async Task<ImportReconciliation> UnwindAsync(ImportJournalEntry entry)
    {
        StagedImportCredentialPairStore.DeleteIfPresent(entry.ExportPath);
        await _journal.ClearAsync(CancellationToken.None);
        _pairs.DeleteStaging();
        LogUnwound(entry.Subject.Value, entry.StepReached);
        return new ImportReconciliation(false, null, (entry.IsRelease ? "the release of " : "the import of ") + entry.Subject.Value + " stopped at " + entry.StepReached + " before the swap and was unwound");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "the import of {Incoming} had passed the swap at {Step}; finishing it")]
    private partial void LogContinued(string incoming, ImportStep step);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the import of {Incoming} was unwound from {Step}; the live pair was not touched and the leader unclaims")]
    private partial void LogUnwound(string incoming, ImportStep step);
}
