using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Switching;

/// <summary>
/// Observed state of one independent OAuth session family slot belonging to an
/// account. Each session family preserves strict single-holder semantics
/// (<c>duplicates = 0</c>) independently of sibling families on the same account.
/// </summary>
public sealed record SessionFamilySlot(
    SessionFamilyId Id,
    SlotState State,
    SideName? HeldBy = null,
    bool Returning = false,
    MachineId? HeldByMachine = null);
