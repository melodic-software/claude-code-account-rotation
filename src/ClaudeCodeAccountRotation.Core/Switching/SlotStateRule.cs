using System.Diagnostics.CodeAnalysis;
using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.Core.Switching;

public static class SlotStateRule
{
    public static SlotState Resolve(
        bool slotFileExists,
        HolderRecord? record,
        SideName thisSide,
        bool transitFileExists,
        MachineId? localMachine = null)
    {
        if (transitFileExists)
        {
            return SlotState.InTransit;
        }

        if (slotFileExists)
        {
            return SlotState.Parked;
        }

        if (record is null)
        {
            return SlotState.NeverLoggedIn;
        }

        return IsHeldBy(record, thisSide, localMachine)
            ? SlotState.HeldHere
            : SlotState.HeldElsewhere;
    }

    public static bool IsLocalMachine(HolderRecord record, MachineId? localMachine)
    {
        ArgumentNullException.ThrowIfNull(record);
        return record.Machine is null || record.Machine == localMachine;
    }

    public static bool IsHeldBy([NotNullWhen(true)] HolderRecord? record, SideName side, MachineId? localMachine) =>
        record is not null && record.Side == side && IsLocalMachine(record, localMachine);
}
