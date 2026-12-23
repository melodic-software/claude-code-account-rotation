using System.Security.Cryptography;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Switching;

/// <summary>Outcome of a completed remote peer switch.</summary>
internal sealed record RemoteSwitchOutcome(
    TargetId Target,
    AccountEmail Now,
    AccountEmail? ParkedAs,
    DateTimeOffset At,
    string? VersionDrift = null);

/// <summary>Result of reading a remote machine's peer-v2 dashboard.</summary>
internal sealed record RemoteMachineStatus(
    MachineId Machine,
    bool Compatible,
    string? VersionDrift,
    IReadOnlyList<PeerV2Protocol.PeerV2SideView> Sides,
    string Detail);

/// <summary>Result of reconciling an open remote hand-off journal.</summary>
internal sealed record RemoteSwitchReconciliation(string Outcome, bool Resolved);

/// <summary>Storage dependencies for <see cref="RemotePeerSwitch"/>.</summary>
internal sealed record RemotePeerSwitchStorage(
    FileSystemCredentialPairStore Pairs,
    ProfileFolderStore Profiles,
    RemoteSwitchJournal Journal,
    CredentialMutationGate Gate,
    SwitchOptions Options)
{
    public required ILoginSessionRunner Logins { get; init; }

    public required RecoveryFiles Recovery { get; init; }

    public required QuotaState Quota { get; init; }
}

/// <summary>
/// Leader coordinator for two-phase network switches (N1–N4) over
/// <see cref="IPeerTransport"/> and <see cref="IPeerCrypto"/>.
/// Claims pairs into <c>.transit/&lt;machine&gt;/&lt;side&gt;/</c>, seals
/// payloads end-to-end, verifies decrypted exports on disk via fresh read-back
/// before committing, and never blind-cancels on disconnect or timeout.
/// </summary>
internal sealed partial class RemotePeerSwitch : IDisposable
{
    private const int MinimumRemoteProtocolVersion = 2;

    private readonly IPeerTransport _transport;
    private readonly IPeerCrypto _crypto;
    private readonly RemotePeerSwitchStorage _storage;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _handOff = new(1, 1);

    public RemotePeerSwitch(
        IPeerTransport transport,
        IPeerCrypto crypto,
        RemotePeerSwitchStorage storage,
        TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(crypto);
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(clock);
        _transport = transport;
        _crypto = crypto;
        _storage = storage;
        _clock = clock;
    }

    public void Dispose() => _handOff.Dispose();

    public async Task<Result<RemoteMachineStatus, string>> ReadDashboardAsync(
        MachineId machine,
        CancellationToken cancellationToken)
    {
        TargetId target = new(machine, SideName.Windows);
        Result<PeerV2Protocol.PeerV2DashboardView, string> response =
            await SendJsonAsync<PeerV2Protocol.PeerV2DashboardView>(target, "GET /api/peer/v2/dashboard", body: null, cancellationToken);
        if (response.IsFailure)
        {
            return Result<RemoteMachineStatus, string>.Failure(response.Error);
        }

        PeerV2Protocol.PeerV2DashboardView view = response.Value;
        var peerProtocol = ProtocolVersion.FromWire(view.ProtocolVersion);
        bool compatible = peerProtocol.Value >= MinimumRemoteProtocolVersion
            && ProtocolVersion.Current.IsCompatibleWith(peerProtocol);
        string? drift = string.Equals(view.AppVersion, AppComposition.Version, StringComparison.Ordinal)
            ? null
            : "remote app version " + view.AppVersion + " differs from local " + AppComposition.Version;
        string detail = "incompatible wire protocol " + peerProtocol;
        if (compatible)
        {
            detail = drift is null ? "online" : "online (version drift: " + drift + ")";
        }

        return Result<RemoteMachineStatus, string>.Success(
            new RemoteMachineStatus(machine, compatible, drift, view.Sides, detail));
    }

    public async Task<Result<RemoteSwitchOutcome, SwitchRefusal>> SwitchToAsync(
        TargetId target,
        AccountEmail incoming,
        CancellationToken cancellationToken)
    {
        if (!await _handOff.WaitAsync(TimeSpan.Zero, cancellationToken))
        {
            return Result<RemoteSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.MutationInProgress);
        }

        try
        {
            if (await _storage.Journal.ReadOpenAsync(cancellationToken) is not null)
            {
                RemoteSwitchReconciliation reconciled = await ReconcileLockedAsync(cancellationToken);
                if (!reconciled.Resolved || await _storage.Journal.ReadOpenAsync(cancellationToken) is not null)
                {
                    return Result<RemoteSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.LiveIdentityUnverified);
                }
            }

            Result<RemoteMachineStatus, string> status = await ReadDashboardAsync(target.Machine, cancellationToken);
            if (status.IsFailure || !status.Value.Compatible)
            {
                return Result<RemoteSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.SideOffline);
            }

            PeerV2Protocol.PeerV2SideView? targetSideView = status.Value.Sides
                .FirstOrDefault(side => string.Equals(side.Side, target.Side.Value, StringComparison.OrdinalIgnoreCase));
            if (targetSideView is null || !targetSideView.Online)
            {
                return Result<RemoteSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.SideOffline);
            }

            Result<RemoteSwitchJournalEntry, SwitchRefusal> claimed =
                await PlanAndClaimAsync(target, incoming, targetSideView, cancellationToken);
            if (claimed.IsFailure)
            {
                return Result<RemoteSwitchOutcome, SwitchRefusal>.Failure(claimed.Error);
            }

            return await ExecuteHandOffAsync(claimed.Value, status.Value.VersionDrift, cancellationToken);
        }
        finally
        {
            _handOff.Release();
        }
    }

    public async Task<RemoteSwitchReconciliation> ReconcileAsync(CancellationToken cancellationToken)
    {
        if (!await _handOff.WaitAsync(TimeSpan.Zero, cancellationToken))
        {
            return new RemoteSwitchReconciliation("remote hand-off in flight", Resolved: false);
        }

        try
        {
            return await ReconcileLockedAsync(cancellationToken);
        }
        finally
        {
            _handOff.Release();
        }
    }

    private async Task<RemoteSwitchReconciliation> ReconcileLockedAsync(CancellationToken cancellationToken)
    {
        RemoteSwitchJournalEntry? entry = await _storage.Journal.ReadOpenAsync(cancellationToken);
        if (entry is null)
        {
            return await ReconcileOrphansAsync(cancellationToken);
        }

        if (entry.StepReached == WslSwitchStep.Imported)
        {
            await CompleteParkAsync(entry, cancellationToken);
            return new RemoteSwitchReconciliation("reconciled forward: completed pending park for " + entry.Incoming.Email.Value, Resolved: true);
        }

        string statusOp = "GET /api/peer/v2/import-status?email="
            + Uri.EscapeDataString(entry.Incoming.Email.Value)
            + "&side=" + Uri.EscapeDataString(entry.Target.Side.Value)
            + "&fingerprint=" + Uri.EscapeDataString(entry.Incoming.Fingerprint.Sha256Hex);
        Result<PeerV2Protocol.PeerV2ImportStatusView, string> asked =
            await SendJsonAsync<PeerV2Protocol.PeerV2ImportStatusView>(entry.Target, statusOp, body: null, cancellationToken);
        if (asked.IsFailure)
        {
            return new RemoteSwitchReconciliation("remote peer unreachable; journal kept open for recovery", Resolved: false);
        }

        PeerV2Protocol.PeerV2ImportStatusView status = asked.Value;
        if (status.Imported)
        {
            await CompleteParkAsync(entry, cancellationToken);
            return new RemoteSwitchReconciliation("reconciled forward: remote peer already imported " + entry.Incoming.Email.Value, Resolved: true);
        }

        if (string.Equals(status.JournalStep, ImportStep.Exported.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            if (entry.StepReached == WslSwitchStep.ExportVerified)
            {
                Result<RemoteSwitchOutcome, SwitchRefusal> finished = await CommitAndParkAsync(entry, versionDrift: null, cancellationToken);
                return finished.IsSuccess
                    ? new RemoteSwitchReconciliation("reconciled forward: committed verified export", Resolved: true)
                    : new RemoteSwitchReconciliation("commit retry stalled: " + finished.Error, Resolved: false);
            }

            await SendAbortAsync(entry.Target, entry.Incoming.Email, cancellationToken);
            await UnclaimAsync(entry, cancellationToken);
            return new RemoteSwitchReconciliation("reconciled backward: aborted unverified export and reclaimed slot", Resolved: true);
        }

        await UnclaimAsync(entry, cancellationToken);
        return new RemoteSwitchReconciliation("reconciled backward: remote confirmed not imported and slot reclaimed", Resolved: true);
    }

    internal string RemoteMailboxPath(TargetId target) =>
        Path.Combine(
            Path.GetFullPath(_storage.Options.ProfilesRoot),
            FileSystemCredentialPairStore.TransitDirectoryName,
            target.Machine.Value,
            target.Side.Value);

    internal string RemoteClaimedPath(TargetId target, string folderPath) =>
        Path.Combine(RemoteMailboxPath(target), FileSystemCredentialPairStore.ClaimedFileName(SessionFamilyStore.SlotKey(_storage.Options.ProfilesRoot, folderPath)));

    internal string RemoteExportPath(TargetId target, string folderPath) =>
        RemoteClaimedPath(target, folderPath) + FileSystemCredentialPairStore.IncomingSuffix;

    private async Task<Result<RemoteSwitchJournalEntry, SwitchRefusal>> PlanAndClaimAsync(
        TargetId target,
        AccountEmail incoming,
        PeerV2Protocol.PeerV2SideView sideView,
        CancellationToken cancellationToken)
    {
        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await _storage.Gate.AcquireAsync(_storage.Options.MutationGateTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                return Result<RemoteSwitchJournalEntry, SwitchRefusal>.Failure(SwitchRefusal.MutationInProgress);
            }

            if (await _storage.Journal.ReadOpenAsync(cancellationToken) is not null
                || await new SwitchJournal(_storage.Options.AppDataDirectory).ReadOpenAsync(cancellationToken) is not null)
            {
                return Result<RemoteSwitchJournalEntry, SwitchRefusal>.Failure(SwitchRefusal.LiveIdentityUnverified);
            }

            AccountEmail? remoteLive = string.IsNullOrWhiteSpace(sideView.LiveAccount)
                ? null
                : AccountEmail.Parse(sideView.LiveAccount).Match(static parsed => (AccountEmail?)parsed, static _ => null);
            if (remoteLive == incoming)
            {
                return Result<RemoteSwitchJournalEntry, SwitchRefusal>.Failure(SwitchRefusal.AlreadyOnTarget);
            }

            string accountFolder = _storage.Profiles.FolderPathFor(incoming);
            DateTimeOffset now = _clock.GetUtcNow();
            Result<(string SlotPath, CredentialPair Pair), SwitchRefusal> selected =
                await SelectIncomingSlotAsync(incoming, accountFolder, now, cancellationToken);
            if (selected.IsFailure)
            {
                return Result<RemoteSwitchJournalEntry, SwitchRefusal>.Failure(selected.Error);
            }

            string incomingFolder = selected.Value.SlotPath;
            CredentialPair pair = selected.Value.Pair;

            OAuthAccountBlock? account = await _storage.Profiles.ReadAccountAsync(accountFolder, cancellationToken);
            if (account is null || account.Email is null)
            {
                return Result<RemoteSwitchJournalEntry, SwitchRefusal>.Failure(SwitchRefusal.TargetHasNoAccountBlock);
            }

            RemoteSwitchSlotRef? outgoing = null;
            if (remoteLive is AccountEmail leaving && !string.IsNullOrWhiteSpace(sideView.LiveFingerprint))
            {
                string outgoingFolder = await ResolveOutgoingSlotPathAsync(target, leaving, cancellationToken);
                outgoing = new RemoteSwitchSlotRef(
                    leaving,
                    new RefreshTokenFingerprint(sideView.LiveFingerprint),
                    outgoingFolder,
                    VerifiedAccountBlock(sideView.LiveAccountBlock, leaving));
            }

            RemoteSwitchJournalEntry entry = new(
                target,
                new RemoteSwitchSlotRef(incoming, pair.Fingerprint, incomingFolder, account.Raw.DeepClone().AsObject()),
                outgoing,
                WslSwitchStep.Claimed,
                now);
            await _storage.Journal.WriteAsync(entry, CancellationToken.None);

            SessionFamilyId incomingFamily = SessionFamilyStore.FamilyIdFor(_storage.Options.ProfilesRoot, incomingFolder);
            SessionFamilyId? recordedFamily = incomingFamily.IsDefault ? null : incomingFamily;
            bool holderWritten = false;
            try
            {
                await HolderRecordFile.WriteAsync(
                    incomingFolder,
                    new HolderRecord(target.Side, pair.Fingerprint, now, target.Machine, recordedFamily),
                    CancellationToken.None);
                holderWritten = true;

                string claimedPath = RemoteClaimedPath(target, incomingFolder);
                Directory.CreateDirectory(RemoteMailboxPath(target));
                RenameOnSameVolume(
                    Path.Combine(incomingFolder, FileSystemCredentialPairStore.FileName),
                    claimedPath);
            }
            catch
            {
                if (holderWritten)
                {
                    await HolderRecordFile.DeleteAsync(incomingFolder, CancellationToken.None);
                }

                await _storage.Journal.ClearAsync(CancellationToken.None);
                throw;
            }

            return Result<RemoteSwitchJournalEntry, SwitchRefusal>.Success(entry);
        }
        finally
        {
            permit?.Dispose();
        }
    }

    private async Task<Result<RemoteSwitchOutcome, SwitchRefusal>> ExecuteHandOffAsync(
        RemoteSwitchJournalEntry entry,
        string? versionDrift,
        CancellationToken cancellationToken)
    {
        string claimedPath = RemoteClaimedPath(entry.Target, entry.Incoming.FolderPath);
        byte[] claimedBytes = await SharedFileReader.ReadAllBytesAsync(claimedPath, cancellationToken);
        PeerV2Protocol.SealedPayloadWire sealedCredentials;
        try
        {
            byte[] aad = PeerV2Protocol.ImportAad(
                entry.Incoming.Email.Value,
                entry.Target.Side.Value,
                entry.Incoming.Fingerprint.Sha256Hex);
            Result<SealedPeerPayload, string> sealedResult = _crypto.Seal(claimedBytes, entry.Target.Machine, aad);
            if (sealedResult.IsFailure)
            {
                await UnclaimAsync(entry, CancellationToken.None);
                return Result<RemoteSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.SideOffline);
            }

            sealedCredentials = PeerV2Protocol.ToWire(sealedResult.Value);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(claimedBytes);
        }

        PeerV2Protocol.PeerV2ImportRequestBody requestBody = new()
        {
            Email = entry.Incoming.Email.Value,
            TargetSide = entry.Target.Side.Value,
            Fingerprint = entry.Incoming.Fingerprint.Sha256Hex,
            Account = entry.Incoming.AccountBlock?.DeepClone().AsObject(),
            SealedCredentials = sealedCredentials,
        };

        Result<PeerV2Protocol.PeerV2ImportAnswerView, string> answered =
            await SendJsonAsync<PeerV2Protocol.PeerV2ImportAnswerView>(entry.Target, "POST /api/peer/v2/import", requestBody, cancellationToken);
        if (answered.IsFailure)
        {
            return Result<RemoteSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.SideOffline);
        }

        PeerV2Protocol.PeerV2ImportAnswerView answer = answered.Value;
        if (answer.AlreadyImported)
        {
            RemoteSwitchJournalEntry imported = entry with { StepReached = WslSwitchStep.Imported };
            await _storage.Journal.WriteAsync(imported, CancellationToken.None);
            await CompleteParkAsync(imported, CancellationToken.None);
            return Result<RemoteSwitchOutcome, SwitchRefusal>.Success(new RemoteSwitchOutcome(
                entry.Target,
                entry.Incoming.Email,
                entry.Outgoing?.Email,
                _clock.GetUtcNow(),
                versionDrift));
        }

        RemoteSwitchJournalEntry verifiedEntry;
        if (!string.IsNullOrWhiteSpace(answer.ExportedFingerprint))
        {
            Result<RemoteSwitchSlotRef, SwitchRefusal> verifiedExport =
                await VerifyAndWriteExportAsync(entry, answer, cancellationToken);
            if (verifiedExport.IsFailure)
            {
                await SendAbortAsync(entry.Target, entry.Incoming.Email, CancellationToken.None);
                await UnclaimAsync(entry, CancellationToken.None);
                return Result<RemoteSwitchOutcome, SwitchRefusal>.Failure(verifiedExport.Error);
            }

            verifiedEntry = entry with
            {
                Outgoing = verifiedExport.Value,
                StepReached = WslSwitchStep.ExportVerified,
            };
        }
        else
        {
            verifiedEntry = entry with { StepReached = WslSwitchStep.ExportVerified };
        }

        await _storage.Journal.WriteAsync(verifiedEntry, CancellationToken.None);
        return await CommitAndParkAsync(verifiedEntry, versionDrift, cancellationToken);
    }

    private async Task<Result<RemoteSwitchSlotRef, SwitchRefusal>> VerifyAndWriteExportAsync(
        RemoteSwitchJournalEntry entry,
        PeerV2Protocol.PeerV2ImportAnswerView answer,
        CancellationToken cancellationToken)
    {
        Result<SealedPeerPayload, string> wireExport = PeerV2Protocol.FromWire(answer.SealedExport);
        if (wireExport.IsFailure)
        {
            return Result<RemoteSwitchSlotRef, SwitchRefusal>.Failure(SwitchRefusal.ExportNotVerified);
        }

        AccountEmail? outgoingEmail = string.IsNullOrWhiteSpace(answer.Outgoing)
            ? entry.Outgoing?.Email
            : AccountEmail.Parse(answer.Outgoing).Match(static parsed => (AccountEmail?)parsed, static _ => null);
        if (outgoingEmail is not AccountEmail leaving)
        {
            return Result<RemoteSwitchSlotRef, SwitchRefusal>.Failure(SwitchRefusal.ExportNotVerified);
        }

        RefreshTokenFingerprint expectedFp = new(answer.ExportedFingerprint!.Trim());
        byte[] exportAad = PeerV2Protocol.ExportAad(leaving.Value, entry.Target.Side.Value, expectedFp.Sha256Hex);
        Result<ReadOnlyMemory<byte>, string> unsealed = _crypto.Unseal(wireExport.Value, entry.Target.Machine, exportAad);
        if (unsealed.IsFailure)
        {
            return Result<RemoteSwitchSlotRef, SwitchRefusal>.Failure(SwitchRefusal.ExportNotVerified);
        }

        string outgoingFolder = entry.Outgoing?.Email == leaving
            ? entry.Outgoing.FolderPath
            : await ResolveOutgoingSlotPathAsync(entry.Target, leaving, cancellationToken);
        JsonObject? fallbackBlock = entry.Outgoing?.Email == leaving
            ? VerifiedAccountBlock(entry.Outgoing.AccountBlock, leaving)
            : null;
        RemoteSwitchSlotRef verifiedOutgoing = new(
            leaving,
            expectedFp,
            outgoingFolder,
            VerifiedAccountBlock(answer.OutgoingAccount, leaving) ?? fallbackBlock);
        if (entry.Outgoing?.Email != leaving || entry.Outgoing?.Fingerprint != expectedFp)
        {
            await _storage.Journal.WriteAsync(entry with { Outgoing = verifiedOutgoing }, CancellationToken.None);
        }

        string exportPath = RemoteExportPath(entry.Target, outgoingFolder);
        byte[] exportPlaintext = unsealed.Value.ToArray();
        try
        {
            Directory.CreateDirectory(RemoteMailboxPath(entry.Target));
            AtomicBytesFile.WriteOwnerOnly(exportPath, exportPlaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(exportPlaintext);
        }

        CredentialPair? readBack = await StagedImportCredentialPairStore.ReadFreshAsync(exportPath, cancellationToken);
        if (readBack is null || readBack.Fingerprint != expectedFp)
        {
            StagedImportCredentialPairStore.DeleteIfPresent(exportPath);
            return Result<RemoteSwitchSlotRef, SwitchRefusal>.Failure(SwitchRefusal.ExportNotVerified);
        }

        return Result<RemoteSwitchSlotRef, SwitchRefusal>.Success(verifiedOutgoing);
    }

    private async Task<Result<RemoteSwitchOutcome, SwitchRefusal>> CommitAndParkAsync(
        RemoteSwitchJournalEntry entry,
        string? versionDrift,
        CancellationToken cancellationToken)
    {
        PeerV2Protocol.PeerV2CommitBody commitBody = new()
        {
            Email = entry.Incoming.Email.Value,
            TargetSide = entry.Target.Side.Value,
        };
        Result<PeerV2Protocol.PeerV2CommitResultView, string> committed =
            await SendJsonAsync<PeerV2Protocol.PeerV2CommitResultView>(entry.Target, "POST /api/peer/v2/import/commit", commitBody, cancellationToken);
        if (committed.IsFailure)
        {
            return Result<RemoteSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.SideOffline);
        }

        RemoteSwitchSlotRef? committedOutgoing = entry.Outgoing;
        if (committedOutgoing is not null
            && VerifiedAccountBlock(committed.Value.OutgoingAccount, committedOutgoing.Email) is JsonObject authoritativeBlock)
        {
            committedOutgoing = committedOutgoing with { AccountBlock = authoritativeBlock };
        }

        RemoteSwitchJournalEntry imported = entry with { Outgoing = committedOutgoing, StepReached = WslSwitchStep.Imported };
        await _storage.Journal.WriteAsync(imported, CancellationToken.None);
        await CompleteParkAsync(imported, CancellationToken.None);

        return Result<RemoteSwitchOutcome, SwitchRefusal>.Success(new RemoteSwitchOutcome(
            entry.Target,
            entry.Incoming.Email,
            entry.Outgoing?.Email,
            _clock.GetUtcNow(),
            versionDrift));
    }

    private static JsonObject? VerifiedAccountBlock(JsonObject? block, AccountEmail expectedEmail)
    {
        if (block is null)
        {
            return null;
        }

        try
        {
            return OAuthAccountBlock.FromJson(block).Email == expectedEmail
                ? block.DeepClone().AsObject()
                : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
