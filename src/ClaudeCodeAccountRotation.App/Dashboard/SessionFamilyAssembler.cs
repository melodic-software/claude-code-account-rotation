using System.Globalization;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Dashboard;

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

internal sealed record CardContext(
    Roster Roster,
    IReadOnlyList<WslSideState> Sides,
    WindowsHold Hold,
    DateTimeOffset CapturedAt,
    string? CliLoggedOutSentence,
    Func<HolderRecord, string> FormatHolder,
    List<string> Warnings)
{
    public bool CliLoggedOut => CliLoggedOutSentence is not null;
}

internal sealed class SessionFamilyAssembler(
    ICredentialPairStore pairs,
    SharedStoreSlots slots,
    RecoveryFiles recovery,
    QuotaState quota)
{
    public async Task<CardSessionSummary> ReadAsync(
        AccountEmail email,
        string accountFolder,
        CardContext context,
        CancellationToken cancellationToken)
    {
        WindowsHold hold = context.Hold;
        IReadOnlyList<SessionFamilySlotDetail> details = await SessionFamilySlotReader.ReadSlotsAsync(
            email, accountFolder, hold, slots, cancellationToken);
        if (context.CliLoggedOut)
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
        SupersededFamily? superseded = await slots.ReadSupersededAsync(email, accountFolder, primary.HasCredentials, hold, cancellationToken);
        if (superseded is { Stale: true })
        {
            await slots.DropStaleSupersededAsync(email, accountFolder, superseded, hold, cancellationToken);
        }
        else if (superseded is not null)
        {
            context.Warnings.Add(email.Value + " has a second token family on the " + superseded.Record.Side.Value
                + " side, superseded here on " + superseded.Record.Since.ToString("u", CultureInfo.InvariantCulture)
                + ". Switching that side away from the account quarantines that family; nothing else touches it.");
        }

        CredentialPair? usableParkedPair = await FirstUsableParkedPairAsync(email, details, context.Roster.Find(email), context.CapturedAt, cancellationToken);

        SessionFamilySummary summary = MultiSessionPolicy.Summarize([.. details.Select(static detail => detail.ToCoreSlot())]);
        List<string> activeHolderLabels = ActiveHolderLabels(email, details, context.Sides, context.FormatHolder);

        var detailById = details.ToDictionary(static detail => detail.Id);
        IReadOnlyList<SessionFamilyView> views = [.. summary.Families.Select(slot => ToView(slot, detailById.GetValueOrDefault(slot.Id), context.FormatHolder))];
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

    private async Task<CredentialPair?> FirstUsableParkedPairAsync(
        AccountEmail email,
        IReadOnlyList<SessionFamilySlotDetail> details,
        RosterEntry? rosterEntry,
        DateTimeOffset capturedAt,
        CancellationToken cancellationToken)
    {
        foreach (SessionFamilySlotDetail detail in details.Where(static detail => detail.EffectiveState == SlotState.Parked && detail.HasCredentials))
        {
            if (await ReadUsableParkedSlotAsync(email, detail.SlotPath, rosterEntry, capturedAt, cancellationToken) is CredentialPair usable)
            {
                return usable;
            }
        }

        return null;
    }

    private static List<string> ActiveHolderLabels(
        AccountEmail email,
        IReadOnlyList<SessionFamilySlotDetail> details,
        IReadOnlyList<WslSideState> sides,
        Func<HolderRecord, string> formatHolder)
    {
        IEnumerable<string> slotHolders = details
            .Where(static detail => detail.EffectiveState != SlotState.InTransit)
            .Select(detail => HolderLabel(detail.ToCoreSlot(), detail, formatHolder))
            .OfType<string>();
        IEnumerable<string> liveSides = sides
            .Where(side => side.Online && side.LiveAccount == email && !side.LiveLoginDead)
            .Select(static side => SessionFamilyStore.HolderDisplayLabel(side.Side));
        return [.. slotHolders.Concat(liveSides).Distinct(StringComparer.OrdinalIgnoreCase)];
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
        Func<HolderRecord, string> formatHolder)
    {
        string state = slot.State switch
        {
            SlotState.HeldHere or SlotState.HeldElsewhere => "active",
            SlotState.InTransit => "transit",
            _ => "parked",
        };
        return new SessionFamilyView(slot.Id.Value, state, HolderLabel(slot, detail, formatHolder));
    }

    private static string? HolderLabel(
        SessionFamilySlot slot,
        SessionFamilySlotDetail? detail,
        Func<HolderRecord, string> formatHolder) => slot.State switch
        {
            SlotState.HeldHere => SessionFamilyStore.HolderDisplayLabel(PeerV2ImportHandler.LocalSideName),
            SlotState.HeldElsewhere or SlotState.InTransit when detail?.Snapshot?.Record is HolderRecord record => formatHolder(record),
            SlotState.HeldElsewhere or SlotState.InTransit when slot.HeldBy is SideName side => SessionFamilyStore.HolderDisplayLabel(side),
            _ => null,
        };
}
