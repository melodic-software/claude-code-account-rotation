using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed record SessionFamilySlotDetail(
    SessionFamilyId Id,
    string SlotPath,
    bool HasCredentials,
    SlotSnapshot? Snapshot,
    SlotState EffectiveState,
    SideName? HeldBy,
    bool Returning = false,
    MachineId? HeldByMachine = null)
{
    public SessionFamilySlot ToCoreSlot() => new(Id, EffectiveState, HeldBy, Returning, HeldByMachine);
}

internal static class SessionFamilySlotReader
{
    public static async Task<IReadOnlyList<SessionFamilySlotDetail>> ReadSlotsAsync(
        AccountEmail email,
        string accountFolder,
        WindowsHold live,
        SharedStoreSlots slots,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(slots);
        List<SessionFamilySlotDetail> results = [];
        foreach (SessionFamilyId familyId in SessionFamilyStore.ListFamilyIds(accountFolder))
        {
            string slotPath = SessionFamilyStore.SlotPathFor(accountFolder, familyId);
            bool hasCredentials = File.Exists(Path.Combine(slotPath, FileSystemCredentialPairStore.FileName));
            SlotSnapshot? snapshot = await slots.ReadAsync(email, slotPath, hasCredentials, live, cancellationToken, familyId);
            (SlotState state, SideName? heldBy, bool returning) = ResolveEffectiveState(email, familyId, hasCredentials, live, snapshot);
            MachineId? heldByMachine = snapshot?.Record is HolderRecord record
                && state is SlotState.HeldElsewhere or SlotState.InTransit
                && !SlotStateRule.IsLocalMachine(record, slots.LocalMachine)
                ? record.Machine
                : null;
            results.Add(new SessionFamilySlotDetail(familyId, slotPath, hasCredentials, snapshot, state, heldBy, returning, heldByMachine));
        }

        return results;
    }

    private static (SlotState State, SideName? HeldBy, bool Returning) ResolveEffectiveState(
        AccountEmail email,
        SessionFamilyId familyId,
        bool hasCredentials,
        WindowsHold live,
        SlotSnapshot? snapshot)
    {
        if (snapshot is not null)
        {
            SideName? heldBy = snapshot.State switch
            {
                SlotState.HeldHere => SideName.Windows,
                SlotState.HeldElsewhere => snapshot.Record?.Side,
                SlotState.InTransit => snapshot.Record?.Side,
                _ => null,
            };
            return (snapshot.State, heldBy, snapshot.Returning);
        }

        if (live.Account == email && live.EffectiveSessionFamily == familyId)
        {
            return (SlotState.HeldHere, SideName.Windows, false);
        }

        return hasCredentials
            ? (SlotState.Parked, null, false)
            : (SlotState.NeverLoggedIn, null, false);
    }
}
