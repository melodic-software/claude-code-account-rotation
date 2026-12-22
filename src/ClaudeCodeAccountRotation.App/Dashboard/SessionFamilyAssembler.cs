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
    IReadOnlyList<SessionFamilyView> SessionFamilies,
    bool AnyFamilyHeldElsewhere,
    CredentialPair? UsableParkedPair = null,
    HolderRecord? HeldElsewhereRecord = null)
{
    public bool IsMultiActive => ActiveHolders.Count >= 2;

    public bool HasUsableParkedFamily => UsableParkedPair is not null;
}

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
        if (cliLoggedOut)
        {
            details =
            [
                .. details.Select(static detail => detail.EffectiveState == SlotState.HeldHere
                    ? detail with { EffectiveState = SlotState.NeverLoggedIn }
                    : detail),
            ];
        }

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

        SessionFamilySummary summary = MultiSessionPolicy.Summarize([.. details.Select(static detail => detail.ToCoreSlot())]);
        List<string> activeHolderLabels = [];
        void AddActiveHolder(string? label)
        {
            if (label is not null && !activeHolderLabels.Contains(label, StringComparer.OrdinalIgnoreCase))
            {
                activeHolderLabels.Add(label);
            }
        }

        foreach (SessionFamilySlotDetail detail in details.Where(static detail => detail.EffectiveState != SlotState.InTransit))
        {
            AddActiveHolder(HolderLabel(detail.ToCoreSlot(), detail, formatHolder));
        }

        foreach (WslSideState side in sides)
        {
            if (side.Online && side.LiveAccount == email && !side.LiveLoginDead)
            {
                AddActiveHolder(SessionFamilyStore.HolderDisplayLabel(side.Side));
            }
        }

        var detailById = details.ToDictionary(static detail => detail.Id);
        IReadOnlyList<SessionFamilyView> views = [.. summary.Families.Select(slot => ToView(slot, detailById.GetValueOrDefault(slot.Id), formatHolder))];
        bool anyHeldElsewhere = details.Any(static detail => detail.EffectiveState is SlotState.HeldElsewhere or SlotState.InTransit);
        HolderRecord? heldElsewhereRecord = details.FirstOrDefault(static detail => detail.EffectiveState == SlotState.HeldElsewhere)?.Snapshot?.Record
            ?? (primary.EffectiveState == SlotState.InTransit ? primary.Snapshot?.Record : null);

        return new CardSessionSummary(
            primary.Snapshot,
            summary.TotalCount,
            summary.ParkedCount,
            activeHolderLabels,
            views,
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
        return new SessionFamilyView(slot.Id.Value, state, HolderLabel(slot, detail, formatHolder));
    }

    /// <summary>Who holds the slot, or is moving it, as the page names them; null for a slot nobody holds.</summary>
    private static string? HolderLabel(
        SessionFamilySlot slot,
        SessionFamilySlotDetail? detail,
        Func<HolderRecord, string>? formatHolder) => slot.State switch
        {
            SlotState.HeldHere => SessionFamilyStore.HolderDisplayLabel(PeerV2ImportHandler.LocalSideName),
            SlotState.HeldElsewhere or SlotState.InTransit when detail?.Snapshot?.Record is HolderRecord record && formatHolder is not null => formatHolder(record),
            SlotState.HeldElsewhere or SlotState.InTransit when slot.HeldBy is SideName side => SessionFamilyStore.HolderDisplayLabel(side),
            _ => null,
        };
}
