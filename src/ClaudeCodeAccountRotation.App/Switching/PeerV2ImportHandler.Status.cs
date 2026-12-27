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

internal sealed partial class PeerV2ImportHandler
{
    private sealed record StatusQuery(MachineId Caller, AccountEmail? Email, SideName Side, RefreshTokenFingerprint? Fingerprint)
    {
        public bool Covers(AccountEmail email) => Email is null || Email == email;
    }

    public async Task<Result<PeerV2Protocol.PeerV2ImportStatusView, string>> StatusAsync(
        MachineId caller,
        AccountEmail? email,
        SideName? side,
        CancellationToken cancellationToken,
        RefreshTokenFingerprint? fingerprint = null)
    {
        StatusQuery query = new(caller, email, side ?? LocalSideName, fingerprint);
        await _sync.WaitAsync(cancellationToken);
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

            if (_storage.LocalPeers.For(query.Side) is Peer child)
            {
                return await ChildSideStatusAsync(child, query, cancellationToken);
            }

            return query.Side == LocalSideName
                ? StatusAnswer.Success(await LocalSideStatusAsync(query, cancellationToken))
                : StatusAnswer.Failure(UnknownTargetSide(query.Side));
        }
        finally
        {
            _sync.Release();
        }
    }

    private async Task<string?> PendingPatchProblemLockedAsync(StatusQuery query)
    {
        if (await LoadPendingPatchLockedAsync() is not PeerV2PendingPatch pending || pending.Side != query.Side)
        {
            return null;
        }

        if (pending.Caller != query.Caller)
        {
            return OtherPeerOwnershipError;
        }

        return query.Covers(pending.Email)
            ? (await RecoverPendingPatchWithGateLockedAsync(pending)).Error
            : null;
    }

    private StatusAnswer? ActiveImportStatus(StatusQuery query)
    {
        if (GetActive() is not ActiveImport active || active.Side != query.Side)
        {
            return null;
        }

        if (active.Caller != query.Caller)
        {
            return StatusAnswer.Failure(OtherPeerOwnershipError);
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

    private async Task<StatusAnswer?> ReceiptStatusAsync(StatusQuery query, CancellationToken cancellationToken)
    {
        if (query.Email is not AccountEmail email)
        {
            return null;
        }

        Result<PeerV2ImportReceipt?, string> receipt =
            await _receiptStore.FindAsync(query.Caller, email, query.Side, query.Fingerprint, cancellationToken);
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

    private static async Task<StatusAnswer> ChildSideStatusAsync(Peer child, StatusQuery query, CancellationToken cancellationToken)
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

    private async Task<PeerV2Protocol.PeerV2ImportStatusView> LocalSideStatusAsync(StatusQuery query, CancellationToken cancellationToken)
    {
        CredentialPair? live = await StagedImportCredentialPairStore.ReadFreshAsync(LiveCredentialPath, cancellationToken);
        (AccountEmail? liveEmail, OAuthAccountBlock? liveBlock) =
            await ResolveLiveIdentityAsync(live?.Fingerprint, cancellationToken);
        bool imported = live is not null
            && query.Email is AccountEmail wanted
            && (query.Fingerprint is null || live.Fingerprint == query.Fingerprint)
            && (liveEmail == wanted || CompletedHere(query.Caller, wanted, query.Side, live.Fingerprint));
        return new PeerV2Protocol.PeerV2ImportStatusView
        {
            Imported = imported,
            JournalStep = null,
            LiveFingerprint = live?.Fingerprint.Sha256Hex,
            LiveAccountBlock = liveBlock?.Raw.DeepClone().AsObject(),
            Detail = imported ? "imported and live" : "not imported",
        };
    }

    private bool CompletedHere(MachineId caller, AccountEmail email, SideName side, RefreshTokenFingerprint live) =>
        _lastCompleted is CompletedImport done
        && MatchesCompleted(done, caller, email, side)
        && done.IncomingFingerprint == live;
}
