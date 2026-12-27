using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed partial class WslSwitch
{
    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> ParkAsync(Peer peer, WslSwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        using IDisposable permit = await _gate.AcquireAsync(_options.MutationGateTimeout, cancellationToken);

        if (entry.Outgoing is AccountEmail outgoing
            && entry.OutgoingFolderPath is string folder
            && entry.OutgoingFingerprint is RefreshTokenFingerprint fingerprint
            && await ParkOutgoingAsync(peer, entry, new OutgoingFamily(outgoing, folder, fingerprint), cancellationToken) is { } settled)
        {
            return settled;
        }

        if (entry.LoggedOut is AccountEmail loggedOut)
        {
            string loggedOutFolder = await HeldSlotOrAccountFolderAsync(loggedOut, entry.Side, cancellationToken);
            if (_slots.IsLocalSideHolder(await HolderRecordFile.ReadAsync(loggedOutFolder, cancellationToken), entry.Side))
            {
                await _slots.ReleaseAsync(loggedOutFolder, cancellationToken);
            }
        }

        await FinishJournalAsync(entry, cancellationToken);
        LogSwitched(peer.Side.Value, entry.Subject.Value, entry.Outgoing?.Value ?? "none");
        return Result<WslSwitchOutcome, SwitchRefusal>.Success(Outcome(entry));
    }

    private readonly record struct OutgoingFamily(AccountEmail Account, string Folder, RefreshTokenFingerprint Fingerprint);

    private async Task<Result<WslSwitchOutcome, SwitchRefusal>?> ParkOutgoingAsync(
        Peer peer,
        WslSwitchJournalEntry entry,
        OutgoingFamily family,
        CancellationToken cancellationToken)
    {
        (AccountEmail outgoing, string folder, RefreshTokenFingerprint fingerprint) = family;
        await _profiles.EnsureFolderAsync(outgoing, cancellationToken);

        bool slotHoldsPair = ProfileFolderStore.HasCredentials(folder);

        string quarantined = QuarantinePathFor(folder, fingerprint);
        if (!File.Exists(_pairs.ExportPathFor(folder, peer.Side)) && File.Exists(quarantined))
        {
            await _slots.ClearSupersededAsync(folder, cancellationToken);
            await FinishJournalAsync(entry, cancellationToken);
            LogQuarantineAlreadyDone(outgoing.Value, quarantined);
            return Result<WslSwitchOutcome, SwitchRefusal>.Success(Outcome(entry) with { ParkedAs = null, QuarantinedAt = quarantined });
        }

        if (await ForeignFamilyAsync(outgoing, folder, slotHoldsPair, await WindowsHoldAsync(cancellationToken), peer.Side, cancellationToken))
        {
            return await QuarantineForeignFamilyAsync(peer, entry, family, quarantined, cancellationToken);
        }

        if (entry.OutgoingAccount is not null)
        {
            await _profiles.WriteProfileAsync(_sessionFamilies.AccountFolderFor(folder), OAuthAccountBlock.FromJson(entry.OutgoingAccount), cancellationToken);
        }

        if (await _pairs.ReadParkedAsync(folder, cancellationToken) is CredentialPair parked && parked.Fingerprint == fingerprint)
        {
            LogParkAlreadyDone(outgoing.Value);
        }
        else
        {
            Result<Unit, string> promoted = await _pairs.PromoteFromMailboxAsync(folder, peer.Side, fingerprint, cancellationToken);
            if (promoted.IsFailure)
            {
                LogParkRefused(outgoing.Value, promoted.Error);
                return RefuseSwitch(SwitchRefusal.LiveIdentityUnverified);
            }
        }

        await _slots.ReleaseAsync(folder, cancellationToken);
        return null;
    }

    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> QuarantineForeignFamilyAsync(
        Peer peer,
        WslSwitchJournalEntry entry,
        OutgoingFamily family,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        Result<string, string> quarantined = await _pairs.MoveExportToQuarantineAsync(
            family.Folder,
            peer.Side,
            Path.GetDirectoryName(destinationPath)!,
            cancellationToken);
        if (quarantined.IsFailure)
        {
            LogParkRefused(family.Account.Value, quarantined.Error);
            return RefuseSwitch(SwitchRefusal.LiveIdentityUnverified);
        }

        await _slots.ClearSupersededAsync(family.Folder, cancellationToken);
        await FinishJournalAsync(entry, cancellationToken);
        LogFamilyQuarantined(peer.Side.Value, family.Account.Value, quarantined.Value);
        return Result<WslSwitchOutcome, SwitchRefusal>.Success(Outcome(entry) with { ParkedAs = null, QuarantinedAt = quarantined.Value });
    }

    private string QuarantinePathFor(string folder, RefreshTokenFingerprint fingerprint) => Path.Combine(
        _options.SupersededDirectoryFor(folder, fingerprint),
        FileSystemCredentialPairStore.FileName);

    private async Task<bool> ForeignFamilyAsync(
        AccountEmail account,
        string folderPath,
        bool slotHoldsPair,
        WindowsHold hold,
        SideName side,
        CancellationToken cancellationToken) =>
        await _slots.ReadSupersededAsync(account, folderPath, slotHoldsPair, hold, cancellationToken)
            is { Stale: false } superseded && _slots.IsLocalSideHolder(superseded.Record, side);
}
