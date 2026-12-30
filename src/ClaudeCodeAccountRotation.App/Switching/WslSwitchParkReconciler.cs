using System.Globalization;
using System.Runtime.CompilerServices;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed partial class WslSwitchParkReconciler
{
    private readonly PeerRegistry _peers;
    private readonly FileSystemCredentialPairStore _pairs;
    private readonly ProfileFolderStore _profiles;
    private readonly SharedStoreSlots _slots;
    private readonly WslSwitchJournal _journal;
    private readonly CredentialMutationGate _gate;
    private readonly SwitchOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly SessionFamilyStore _sessionFamilies;
    private readonly ILogger _logger;
    private readonly WslSwitchPlanner _planner;

    public WslSwitchParkReconciler(WslSwitchContext context, WslSwitchPlanner planner)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(planner);
        _peers = context.HandOff.Peers;
        _pairs = context.HandOff.Pairs;
        _profiles = context.Files.Profiles;
        _slots = context.Files.Slots;
        _journal = context.HandOff.Journals.HandOff;
        _gate = context.Guards.Gate;
        _options = context.Guards.Options;
        _timeProvider = context.Guards.Clock;
        _sessionFamilies = context.SessionFamilies;
        _logger = context.Logger;
        _planner = planner;
    }

    public async Task<Result<WslSwitchOutcome, SwitchRefusal>> ParkAsync(Peer peer, WslSwitchJournalEntry entry, CancellationToken cancellationToken)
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
            string loggedOutFolder = await _planner.HeldSlotOrAccountFolderAsync(loggedOut, entry.Side, cancellationToken);
            if (_slots.IsLocalSideHolder(await HolderRecordFile.ReadAsync(loggedOutFolder, cancellationToken), entry.Side))
            {
                await _slots.ReleaseAsync(loggedOutFolder, cancellationToken);
            }
        }

        await FinishJournalAsync(entry, cancellationToken);
        LogSwitched(peer.Side.Value, entry.Subject.Value, entry.Outgoing?.Value ?? "none");
        return Result<WslSwitchOutcome, SwitchRefusal>.Success(Outcome(entry));
    }

    public async Task<WslReconciliation> ReconcileOrphansAsync(CancellationToken cancellationToken)
    {
        List<string> acted = [];
        List<string> standing = [];
        foreach (Peer peer in _peers.All)
        {
            string mailbox = FileSystemCredentialPairStore.MailboxPath(_options.ProfilesRoot, peer.Side);
            if (!Directory.Exists(mailbox))
            {
                continue;
            }

            await foreach ((string said, string? unresolvedSlot) in SettleOrphansAsync(peer, mailbox, cancellationToken))
            {
                acted.Add(said);
                if (unresolvedSlot is not null)
                {
                    standing.Add(unresolvedSlot);
                }
            }
        }

        if (acted.Count == 0)
        {
            return new WslReconciliation("no hand-off in flight", null);
        }

        return new WslReconciliation(
            string.Join("; ", acted),
            standing.Count == 0
                ? null
                : "A pair for " + string.Join(", ", standing) + " is in a mailbox under " + _options.ProfilesRoot
                    + " with no hand-off recorded for it; nothing clears that by itself.");
    }

    public async Task JournalAsync(WslSwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        CrashInjection.KillIfConfigured(_options.FailAfterStep, entry.StepReached, beforeJournal: true);
        await _journal.WriteAsync(entry, cancellationToken);
        CrashInjection.KillIfConfigured(_options.FailAfterStep, entry.StepReached, beforeJournal: false);
    }

    public async Task FinishJournalAsync(WslSwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        await JournalAsync(entry with { StepReached = WslSwitchStep.Parked }, cancellationToken);
        await _journal.ClearAsync(cancellationToken);
    }

    public WslReconciliation InTransitBanner(WslSwitchJournalEntry entry, string why, SwitchRefusal? refusal = null)
    {
        bool importOpen = refusal is SwitchRefusal.AbortNotConfirmed or SwitchRefusal.CommitNotConfirmed;
        string settles = importOpen ? "that side ends the import" : "that side answers";
        string cancels = importOpen ? string.Empty : " or you cancel it";
        TimeSpan age = _timeProvider.GetUtcNow() - entry.StartedAt;
        string stuck = age < WslSwitch.StuckAfter
            ? string.Empty
            : " It has been in transit for " + ((int)age.TotalHours).ToString(CultureInfo.InvariantCulture)
                + " hours: nothing clears an in-transit state by itself, so it stands until " + settles + cancels + ".";
        string direction = entry.IsRelease ? " from " : " to ";
        string holds = entry.IsRelease
            ? " it stays with that side until " + settles + "."
            : " it stays claimed until " + settles + ".";
        string advice = importOpen ? " The app tries again by itself; if this message stays, restart the app on that side." : string.Empty;
        return new WslReconciliation(
            "the hand-off of " + entry.Subject.Value + direction + entry.Side.Value + " is at " + entry.StepReached + " and " + why,
            entry.Subject.Value + " is in transit" + direction + entry.Side.Value + " (" + why + ");" + holds + advice + stuck);
    }

    public WslSwitchOutcome Outcome(WslSwitchJournalEntry entry) =>
        new(entry.Side, entry.Incoming, entry.Outgoing, _timeProvider.GetUtcNow(), LoggedOut: entry.LoggedOut);

    public static string Stalled(SwitchRefusal refusal, WslSwitchJournalEntry entry) => refusal switch
    {
        SwitchRefusal.SideOffline => "the side stopped answering mid-hand-off",
        SwitchRefusal.AbortNotConfirmed => "the login that side exported failed its check, and that side did not cancel the import",
        SwitchRefusal.CommitNotConfirmed => "that side has not finished the import",
        SwitchRefusal.ExportNotVerified =>
            "that side has already imported it and exported a pair for an account other than " + (entry.Outgoing?.Value ?? "none")
                + ", so nothing here can name a slot for it; the exported pair is in the mailbox and no code path will park it",
        SwitchRefusal.LiveIdentityUnverified => "the pair that came back could not be put anywhere; it is in the mailbox",
        _ => "the hand-off was refused with " + refusal,
    };

    private readonly record struct OutgoingFamily(AccountEmail Account, string Folder, RefreshTokenFingerprint Fingerprint);

    private async Task<Result<WslSwitchOutcome, SwitchRefusal>?> ParkOutgoingAsync(
        Peer peer,
        WslSwitchJournalEntry entry,
        OutgoingFamily family,
        CancellationToken cancellationToken)
    {
        (AccountEmail outgoing, string folder, RefreshTokenFingerprint fingerprint) = family;
        await _profiles.EnsureFolderAsync(outgoing, cancellationToken);

        string quarantined = QuarantinePathFor(folder, fingerprint);
        if (!File.Exists(_pairs.ExportPathFor(folder, peer.Side)) && File.Exists(quarantined))
        {
            await _slots.ClearSupersededAsync(folder, cancellationToken);
            await FinishJournalAsync(entry, cancellationToken);
            LogQuarantineAlreadyDone(outgoing.Value, quarantined);
            return Result<WslSwitchOutcome, SwitchRefusal>.Success(Outcome(entry) with { ParkedAs = null, QuarantinedAt = quarantined });
        }

        if (await _planner.ForeignFamilyAsync(outgoing, folder, await _planner.WindowsHoldAsync(cancellationToken), peer.Side, cancellationToken))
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
                return Result<WslSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.LiveIdentityUnverified);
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
            return Result<WslSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.LiveIdentityUnverified);
        }

        await _slots.ClearSupersededAsync(family.Folder, cancellationToken);
        await FinishJournalAsync(entry, cancellationToken);
        LogFamilyQuarantined(peer.Side.Value, family.Account.Value, quarantined.Value);
        return Result<WslSwitchOutcome, SwitchRefusal>.Success(Outcome(entry) with { ParkedAs = null, QuarantinedAt = quarantined.Value });
    }

    private string QuarantinePathFor(string folder, RefreshTokenFingerprint fingerprint) => Path.Combine(
        _options.SupersededDirectoryFor(folder, fingerprint),
        FileSystemCredentialPairStore.FileName);

    private async IAsyncEnumerable<(string Said, string? UnresolvedSlot)> SettleOrphansAsync(
        Peer peer,
        string mailbox,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (string path in Directory.EnumerateFiles(mailbox))
        {
            string name = Path.GetFileName(path);
            if (!SessionFamilyStore.TryResolveMailboxSlot(_options.ProfilesRoot, name, out string folder, out AccountEmail email, out bool isExport))
            {
                continue;
            }

            string slotLabel = SessionFamilyStore.SlotKey(_options.ProfilesRoot, folder);
            (string said, bool resolved) = isExport
                ? await ParkOrphanExportAsync(peer, folder, slotLabel, cancellationToken)
                : await UnclaimOrphanAsync(peer, folder, email, slotLabel, cancellationToken);
            yield return (said, resolved ? null : slotLabel);
        }
    }

    private async Task<(string Said, bool Resolved)> ParkOrphanExportAsync(Peer peer, string folder, string folderName, CancellationToken cancellationToken)
    {
        Result<RefreshTokenFingerprint, string> exported = await _pairs.ReadExportedFingerprintAsync(folder, peer.Side, cancellationToken);
        if (exported.IsFailure)
        {
            LogParkRefused(folderName, exported.Error);
            return ("an export for " + folderName + " is in the mailbox and could not be read: " + exported.Error, false);
        }

        using IDisposable permit = await _gate.AcquireAsync(_options.MutationGateTimeout, cancellationToken);
        Result<Unit, string> promoted = await _pairs.PromoteFromMailboxAsync(folder, peer.Side, exported.Value, cancellationToken);
        if (promoted.IsFailure)
        {
            LogParkRefused(folderName, promoted.Error);
            return ("an export for " + folderName + " could not be parked: " + promoted.Error, false);
        }

        await _slots.ReleaseAsync(folder, cancellationToken);
        LogOrphanParked(folderName);
        return ("an export for " + folderName + " with no journal was parked back into its slot", true);
    }

    private async Task<(string Said, bool Resolved)> UnclaimOrphanAsync(Peer peer, string folder, AccountEmail email, string slotLabel, CancellationToken cancellationToken)
    {
        Result<ImportStatus, string> asked = await peer.Instance.ImportStatusAsync(email, cancellationToken);
        if (asked.IsFailure || asked.Value.Imported)
        {
            return ("a claim of " + slotLabel + " with no journal was left alone: "
                + (asked.IsFailure ? asked.Error : "that side says it is imported, so its export is what settles this"), false);
        }

        using IDisposable permit = await _gate.AcquireAsync(_options.MutationGateTimeout, cancellationToken);
        await _pairs.UnclaimFromMailboxAsync(folder, peer.Side, cancellationToken);
        await _slots.ReleaseAsync(folder, cancellationToken);
        LogOrphanUnclaimed(slotLabel);
        return ("a claim of " + slotLabel + " with no journal was put back: " + asked.Value.Detail, true);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "switched {Side} to {Incoming}; {Outgoing} parked back into the store")]
    private partial void LogSwitched(string side, string incoming, string outgoing);

    [LoggerMessage(Level = LogLevel.Information, Message = "the slot for {Outgoing} already holds the pair this hand-off was parking; only the journal was left to finish")]
    private partial void LogParkAlreadyDone(string outgoing);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the export for {Outgoing} could not be parked: {Reason}; it stays in the mailbox")]
    private partial void LogParkRefused(string outgoing, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "an export for {Account} was in the mailbox with no journal; it is parked back in its slot")]
    private partial void LogOrphanParked(string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "a claim of {Account} was in the mailbox with no journal and that side says it never imported it; it is back in its slot")]
    private partial void LogOrphanUnclaimed(string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "a superseded family of {Outgoing} came back from {Side} and was quarantined at {Destination}; it is never promoted and never deleted")]
    private partial void LogFamilyQuarantined(string side, string outgoing, string destination);

    [LoggerMessage(Level = LogLevel.Information, Message = "the superseded family of {Outgoing} is already quarantined at {Destination}; only the journal was left to finish")]
    private partial void LogQuarantineAlreadyDone(string outgoing, string destination);
}
