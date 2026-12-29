using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Switching;
using StatusAnswer = ClaudeCodeAccountRotation.Core.Result<
    ClaudeCodeAccountRotation.App.Adapters.Peers.PeerV2Protocol.PeerV2ImportStatusView,
    string>;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed record PeerV2ImportStatusQuery(
    MachineId Caller,
    AccountEmail? Email,
    SideName Side,
    RefreshTokenFingerprint? Fingerprint)
{
    public bool Covers(AccountEmail email) => Email is null || Email == email;
}

internal sealed class PeerV2ImportStatusReader
{
    private readonly PeerV2ImportRuntime _runtime;
    private readonly PeerV2ImportSlots _slots;
    private readonly PeerV2ImportSession _session;

    public PeerV2ImportStatusReader(
        PeerV2ImportRuntime runtime,
        PeerV2ImportSlots slots,
        PeerV2ImportSession session)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(session);
        _runtime = runtime;
        _slots = slots;
        _session = session;
    }

    public async Task<StatusAnswer> StatusAsync(PeerV2ImportStatusQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        await _runtime.Sync.WaitAsync(cancellationToken);
        try
        {
            if (await PendingPatchProblemLockedAsync(query) is string problem)
            {
                return StatusAnswer.Failure(problem);
            }

            if (ActiveImportStatus(query) is { } exported)
            {
                return exported;
            }

            if (await ReceiptStatusAsync(query, cancellationToken) is { } confirmed)
            {
                return confirmed;
            }

            if (_runtime.Storage.LocalPeers.For(query.Side) is Peer child)
            {
                return await ChildSideStatusAsync(child, query, cancellationToken);
            }

            return query.Side == PeerV2ImportHandler.LocalSideName
                ? StatusAnswer.Success(await LocalSideStatusAsync(query, cancellationToken))
                : StatusAnswer.Failure(PeerV2ImportHandler.UnknownTargetSide(query.Side));
        }
        finally
        {
            _runtime.Sync.Release();
        }
    }

    private async Task<string?> PendingPatchProblemLockedAsync(PeerV2ImportStatusQuery query)
    {
        if (await _session.LoadPendingPatchLockedAsync() is not PeerV2PendingPatch pending || pending.Side != query.Side)
        {
            return null;
        }

        if (pending.Caller != query.Caller)
        {
            return PeerV2ImportHandler.OtherPeerOwnershipError;
        }

        return query.Covers(pending.Email)
            ? (await _session.RecoverPendingPatchWithGateLockedAsync(pending)).Error
            : null;
    }

    private StatusAnswer? ActiveImportStatus(PeerV2ImportStatusQuery query)
    {
        if (_session.GetActive() is not ActiveImport active || active.Side != query.Side)
        {
            return null;
        }

        if (active.Caller != query.Caller)
        {
            return StatusAnswer.Failure(PeerV2ImportHandler.OtherPeerOwnershipError);
        }

        return query.Covers(active.Email)
            ? StatusAnswer.Success(new PeerV2Protocol.PeerV2ImportStatusView
            {
                Imported = false,
                JournalStep = ImportStep.Exported.ToString(),
                LiveFingerprint = active.OutgoingFingerprint?.Sha256Hex,
                LiveAccountBlock = active.OutgoingAccount?.DeepClone().AsObject(),
                Detail = "import exported and waiting for commit",
            })
            : null;
    }

    private async Task<StatusAnswer?> ReceiptStatusAsync(PeerV2ImportStatusQuery query, CancellationToken cancellationToken)
    {
        if (query.Email is not AccountEmail email)
        {
            return null;
        }

        Result<PeerV2ImportReceipt?, string> receipt =
            await _runtime.ReceiptStore.FindAsync(query.Caller, email, query.Side, query.Fingerprint, cancellationToken);
        if (receipt.IsFailure)
        {
            return StatusAnswer.Failure(receipt.Error);
        }

        return receipt.Value is null
            ? null
            : StatusAnswer.Success(new PeerV2Protocol.PeerV2ImportStatusView
            {
                Imported = true,
                JournalStep = null,
                Detail = "imported (confirmed by durable receipt)",
            });
    }

    private static async Task<StatusAnswer> ChildSideStatusAsync(Peer child, PeerV2ImportStatusQuery query, CancellationToken cancellationToken)
    {
        if (query.Email is not AccountEmail email)
        {
            return StatusAnswer.Failure("email is required to query child side " + query.Side.Value);
        }

        Result<ImportStatus, string> asked = await child.Instance.ImportStatusAsync(email, cancellationToken);
        if (asked.IsFailure)
        {
            return StatusAnswer.Failure("child side " + query.Side.Value + " is unreachable: " + asked.Error);
        }

        ImportStatus status = asked.Value;
        bool imported = status.Imported && (query.Fingerprint is null || status.LiveFingerprint == query.Fingerprint);
        return StatusAnswer.Success(new PeerV2Protocol.PeerV2ImportStatusView
        {
            Imported = imported,
            JournalStep = status.JournalStep?.ToString(),
            LiveFingerprint = status.LiveFingerprint?.Sha256Hex,
            LiveAccountBlock = status.LiveAccount?.Raw.DeepClone().AsObject(),
            Detail = imported ? status.Detail : "not imported",
        });
    }

    private async Task<PeerV2Protocol.PeerV2ImportStatusView> LocalSideStatusAsync(PeerV2ImportStatusQuery query, CancellationToken cancellationToken)
    {
        CredentialPair? live = await StagedImportCredentialPairStore.ReadFreshAsync(_runtime.LiveCredentialPath, cancellationToken);
        (AccountEmail? liveEmail, OAuthAccountBlock? liveBlock) =
            await _slots.ResolveLiveIdentityAsync(live?.Fingerprint, cancellationToken);
        bool imported = live is not null
            && query.Email is AccountEmail wanted
            && (query.Fingerprint is null || live.Fingerprint == query.Fingerprint)
            && (liveEmail == wanted || _session.CompletedHere(query.Caller, wanted, query.Side, live.Fingerprint));
        return new PeerV2Protocol.PeerV2ImportStatusView
        {
            Imported = imported,
            JournalStep = null,
            LiveFingerprint = live?.Fingerprint.Sha256Hex,
            LiveAccountBlock = liveBlock?.Raw.DeepClone().AsObject(),
            Detail = imported ? "imported and live" : "not imported",
        };
    }
}
