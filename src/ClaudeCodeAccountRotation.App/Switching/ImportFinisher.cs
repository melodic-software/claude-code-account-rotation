using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed class ImportFinisher(FollowerFiles files, string liveOwnerPath, TimeProvider timeProvider)
{
    internal static async Task JournalAsync(ImportJournal journal, ImportJournalEntry entry, string? failAfterStep, CancellationToken cancellationToken)
    {
        CrashInjection.KillIfConfigured(failAfterStep, entry.StepReached, beforeJournal: true);
        await journal.WriteAsync(entry, cancellationToken);
        CrashInjection.KillIfConfigured(failAfterStep, entry.StepReached, beforeJournal: false);
    }

    public async Task<ImportResult> FinishAsync(
        ImportJournalEntry entry,
        ImportStep from,
        string? failAfterStep,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (from <= ImportStep.Swapped)
        {
            if (entry.ClaimedPath is string claimedPath)
            {
                StagedImportCredentialPairStore.Release(claimedPath);
            }

            await JournalAsync(files.Journal, entry with { StepReached = ImportStep.Released }, failAfterStep, cancellationToken);
        }

        if (from <= ImportStep.Released)
        {
            var account = OAuthAccountBlock.FromJson(entry.IncomingAccount ?? []);
            if (entry.IsRelease)
            {
                await files.StateFile.PatchAccountBlockAsync(account, cancellationToken);
            }
            else
            {
                await files.StateFile.PatchAccountBlockAndOnboardingAsync(account, cancellationToken);
            }
            if (entry.Incoming is AccountEmail incoming && entry.IncomingFingerprint is RefreshTokenFingerprint arriving)
            {
                await LiveOwnerRecord.At(liveOwnerPath, timeProvider, NullLogger.Instance)
                    .WriteAsync(arriving, incoming, account.Email == incoming ? account : null, cancellationToken);
            }
            else
            {
                StagedImportCredentialPairStore.DeleteIfPresent(liveOwnerPath);
            }

            await JournalAsync(files.Journal, entry with { StepReached = ImportStep.Patched }, failAfterStep, cancellationToken);
        }

        await files.Journal.WriteLastImportAsync(
            new LastImportEntry(
                entry.Incoming,
                entry.IncomingFingerprint,
                entry.Outgoing,
                entry.OutgoingFingerprint,
                entry.OutgoingAccount,
                timeProvider.GetUtcNow(),
                entry.RequestedFingerprint),
            cancellationToken);
        await files.Journal.ClearAsync(cancellationToken);
        files.Pairs.DeleteStaging();
        return new ImportResult(entry.Outgoing, entry.OutgoingFingerprint, entry.OutgoingAccount, AlreadyImported: false);
    }
}
