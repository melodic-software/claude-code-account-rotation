using System.Globalization;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Dashboard;

/// <summary>
/// Per-card multi-session aggregation computed by <see cref="SessionFamilyAssembler"/>
/// for <see cref="DashboardAssembler"/>.
/// </summary>
internal sealed record CardSessionSummary(
    SlotSnapshot? PrimarySlot,
    int SessionFamilyCount,
    int ParkedSessionCount,
    IReadOnlyList<string> ActiveHolders,
    bool IsMultiActive,
    IReadOnlyList<SessionFamilyView> SessionFamilies,
    bool HasUsableParkedFamily,
    bool AnyFamilyHeldElsewhere,
    CredentialPair? UsableParkedPair = null,
    HolderRecord? HeldElsewhereRecord = null);

/// <summary>
/// Reads and reconciles all session family slots for one account and builds the
/// token-free dashboard projection (<see cref="CardSessionSummary"/>).
/// </summary>
internal sealed class SessionFamilyAssembler(
    ICredentialPairStore pairs,
    SharedStoreSlots slots,
    RecoveryFiles recovery,
    QuotaState quota)
{
    public async Task<CardSessionSummary> ReadAsync(
        AccountEmail email,
        string accountFolder,
        WindowsHold hold,
        IReadOnlyList<WslSideState> sides,
        RosterEntry? rosterEntry,
        DateTimeOffset capturedAt,
        bool cliLoggedOut,
        List<string> warnings,
        CancellationToken cancellationToken,
        Func<HolderRecord, string>? formatHolder = null)
    {
        IReadOnlyList<SessionFamilySlotDetail> details = await SessionFamilyStore.ReadSlotsAsync(
            email, accountFolder, hold, slots, cancellationToken);

        foreach (SessionFamilySlotDetail detail in details)
        {
            if (detail.Snapshot is { StaleRecord: true } stale)
            {
                await slots.DropStaleRecordAsync(email, detail.SlotPath, stale, hold, cancellationToken);
            }
        }

        SessionFamilySlotDetail primary = details[0];
        if (await slots.ReadSupersededAsync(email, accountFolder, primary.HasCredentials, hold, cancellationToken) is SupersededFamily superseded)
        {
            if (superseded.Stale)
            {
                await slots.DropStaleSupersededAsync(email, accountFolder, superseded, hold, cancellationToken);
            }
            else
            {
                warnings.Add(email.Value + " has a second token family on the " + superseded.Record.Side.Value
                    + " side, superseded here on " + superseded.Record.Since.ToString("u", CultureInfo.InvariantCulture)
                    + ". Switching that side away from the account quarantines that family; nothing else touches it.");
            }
        }

        CredentialPair? usableParkedPair = null;
        foreach (SessionFamilySlotDetail detail in details)
        {
            if (detail.EffectiveState != SlotState.Parked || !detail.HasCredentials)
            {
                continue;
            }

            if (await ReadUsableParkedSlotAsync(email, detail.SlotPath, rosterEntry, capturedAt, cancellationToken) is CredentialPair usable)
            {
                usableParkedPair = usable;
                break;
            }
        }

        List<SessionFamilySlot> coreSlots = [];
        foreach (SessionFamilySlotDetail detail in details)
        {
            SlotState state = detail.EffectiveState == SlotState.HeldHere && cliLoggedOut
                ? SlotState.NeverLoggedIn
                : detail.EffectiveState;
            coreSlots.Add(new SessionFamilySlot(detail.Id, state, detail.HeldBy, detail.Returning));
        }

        SessionFamilySummary summary = MultiSessionPolicy.Summarize(coreSlots);
        List<string> activeHolderLabels = [];
        foreach (SessionFamilySlotDetail detail in details)
        {
            SlotState state = detail.EffectiveState == SlotState.HeldHere && cliLoggedOut
                ? SlotState.NeverLoggedIn
                : detail.EffectiveState;
            string? label = state switch
            {
                SlotState.HeldHere => SessionFamilyStore.HolderDisplayLabel(PeerV2ImportHandler.LocalSideName),
                SlotState.HeldElsewhere when detail.Snapshot?.Record is HolderRecord record && formatHolder is not null => formatHolder(record),
                SlotState.HeldElsewhere when detail.HeldBy is SideName heldSide => SessionFamilyStore.HolderDisplayLabel(heldSide),
                _ => null,
            };
            if (label is not null && !activeHolderLabels.Contains(label, StringComparer.OrdinalIgnoreCase))
            {
                activeHolderLabels.Add(label);
            }
        }

        foreach (WslSideState side in sides)
        {
            if (side.Online && side.LiveAccount == email && !side.LiveLoginDead)
            {
                string label = SessionFamilyStore.HolderDisplayLabel(side.Side);
                if (!activeHolderLabels.Contains(label, StringComparer.OrdinalIgnoreCase))
                {
                    activeHolderLabels.Add(label);
                }
            }
        }

        var detailById = details.ToDictionary(static detail => detail.Id);
        IReadOnlyList<SessionFamilyView> views = [.. summary.Families.Select(slot => ToView(slot, detailById.GetValueOrDefault(slot.Id), formatHolder))];
        bool anyHeldElsewhere = details.Any(static detail => detail.EffectiveState is SlotState.HeldElsewhere or SlotState.InTransit);
        HolderRecord? heldElsewhereRecord = null;
        if (primary.EffectiveState == SlotState.HeldElsewhere)
        {
            heldElsewhereRecord = primary.Snapshot?.Record;
        }
        else if (details.FirstOrDefault(static detail => detail.EffectiveState == SlotState.HeldElsewhere)?.Snapshot?.Record is HolderRecord secondaryHeld)
        {
            heldElsewhereRecord = secondaryHeld;
        }
        else if (primary.EffectiveState == SlotState.InTransit)
        {
            heldElsewhereRecord = primary.Snapshot?.Record;
        }

        return new CardSessionSummary(
            primary.Snapshot,
            summary.TotalCount,
            summary.ParkedCount,
            activeHolderLabels,
            activeHolderLabels.Count >= 2,
            views,
            usableParkedPair is not null,
            anyHeldElsewhere,
            usableParkedPair,
            heldElsewhereRecord);
    }

    private async Task<CredentialPair?> ReadUsableParkedSlotAsync(
        AccountEmail email,
        string slotPath,
        RosterEntry? rosterEntry,
        DateTimeOffset capturedAt,
        CancellationToken cancellationToken)
    {
        if (recovery.HasRecoveryFor(slotPath))
        {
            return null;
        }

        CredentialPair? pair;
        try
        {
            pair = await pairs.ReadParkedAsync(slotPath, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _ = exception;
            return null;
        }

        if (pair is null || (pair.LoginExpiresAt is DateTimeOffset expiresAt && expiresAt <= capturedAt))
        {
            return null;
        }

        bool rejected = quota.IsLoginRejected(email, pair.Fingerprint);
        if (rejected)
        {
            return null;
        }

        bool paused = quota.IsLoginDead(email, pair.Fingerprint, capturedAt);
        return paused && rosterEntry is { Paused: true } ? null : pair;
    }

    private static SessionFamilyView ToView(
        SessionFamilySlot slot,
        SessionFamilySlotDetail? detail,
        Func<HolderRecord, string>? formatHolder)
    {
        string state = slot.State switch
        {
            SlotState.HeldHere or SlotState.HeldElsewhere => "active",
            SlotState.InTransit => "transit",
            _ => "parked",
        };
        string? heldBy = slot.State switch
        {
            SlotState.HeldHere => SessionFamilyStore.HolderDisplayLabel(PeerV2ImportHandler.LocalSideName),
            SlotState.HeldElsewhere or SlotState.InTransit when detail?.Snapshot?.Record is HolderRecord record && formatHolder is not null => formatHolder(record),
            SlotState.HeldElsewhere or SlotState.InTransit when slot.HeldBy is SideName side => SessionFamilyStore.HolderDisplayLabel(side),
            _ => null,
        };
        return new SessionFamilyView(slot.Id.Value, state, heldBy);
    }
}
