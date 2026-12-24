using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Switching;

public sealed record SessionFamilySlot(
    SessionFamilyId Id,
    SlotState State,
    SideName? HeldBy = null,
    bool Returning = false,
    MachineId? HeldByMachine = null);
