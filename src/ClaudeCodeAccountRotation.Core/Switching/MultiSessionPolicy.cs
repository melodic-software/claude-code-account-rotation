using System.Globalization;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Switching;

public sealed record SessionFamilySummary(
    int TotalCount,
    int ParkedCount,
    IReadOnlyList<SideName> ActiveHolders,
    IReadOnlyList<SessionFamilySlot> Families)
{
    public bool IsMultiActive => ActiveHolders.Count >= 2;
}

public enum MultiSessionAssignmentKind
{
    UseParkedFamily,

    AlreadyActiveOnTarget,

    NeedsAdditionalSession,

    BlockedInTransit,

    NoCredentials,
}

public sealed record MultiSessionAssignmentDecision(
    MultiSessionAssignmentKind Kind,
    SessionFamilyId? SelectedFamily,
    IReadOnlyList<SideName> ActiveHolders);

public static class MultiSessionPolicy
{
    public const int MaxFamiliesPerAccount = 8;

    public static SessionFamilySummary Summarize(IReadOnlyList<SessionFamilySlot> slots)
    {
        ArgumentNullException.ThrowIfNull(slots);

        List<SessionFamilySlot> populated = [];
        HashSet<SideName> holderSet = [];
        int parkedCount = 0;

        foreach (SessionFamilySlot slot in slots)
        {
            if (slot.State == SlotState.NeverLoggedIn)
            {
                continue;
            }

            populated.Add(slot);
            if (slot.State == SlotState.Parked)
            {
                parkedCount++;
            }
            else if (ResolveActiveSide(slot) is SideName holder)
            {
                holderSet.Add(holder);
            }
        }

        IReadOnlyList<SideName> holders = [.. holderSet.OrderBy(static side => side == SideName.Windows ? 0 : 1)
            .ThenBy(static side => side.Value, StringComparer.Ordinal)];
        IReadOnlyList<SessionFamilySlot> orderedFamilies = [.. populated.OrderBy(static s => s.Id.IsDefault ? 0 : 1)
            .ThenBy(static s => s.Id.Value, StringComparer.Ordinal)];

        return new SessionFamilySummary(orderedFamilies.Count, parkedCount, holders, orderedFamilies);
    }

    public static MultiSessionAssignmentDecision EvaluateAssignment(
        IReadOnlyList<SessionFamilySlot> slots,
        SideName targetSide)
    {
        ArgumentNullException.ThrowIfNull(slots);
        SessionFamilySummary summary = Summarize(slots);

        if (summary.Families.Any(slot => slot.HeldByMachine is null && ResolveActiveSide(slot) == targetSide))
        {
            return Decide(MultiSessionAssignmentKind.AlreadyActiveOnTarget);
        }

        SessionFamilySlot? free = summary.Families.FirstOrDefault(static slot => slot.State == SlotState.Parked);
        if (free is not null)
        {
            return Decide(MultiSessionAssignmentKind.UseParkedFamily, free.Id);
        }

        if (summary.Families.Any(static slot => slot.State == SlotState.InTransit))
        {
            return Decide(MultiSessionAssignmentKind.BlockedInTransit);
        }

        return Decide(summary.ActiveHolders.Count > 0 || summary.Families.Any(static slot => slot.State is SlotState.HeldHere or SlotState.HeldElsewhere)
            ? MultiSessionAssignmentKind.NeedsAdditionalSession
            : MultiSessionAssignmentKind.NoCredentials);

        MultiSessionAssignmentDecision Decide(MultiSessionAssignmentKind kind, SessionFamilyId? selectedFamily = null) =>
            new(kind, selectedFamily, summary.ActiveHolders);
    }

    public static Result<SessionFamilyId, string> AllocateNextFamilyId(IEnumerable<SessionFamilyId> existing)
    {
        ArgumentNullException.ThrowIfNull(existing);
        HashSet<SessionFamilyId> used = [SessionFamilyId.Default, .. existing];
        if (used.Count >= MaxFamiliesPerAccount)
        {
            return Result<SessionFamilyId, string>.Failure(
                "An account supports at most " + MaxFamiliesPerAccount.ToString(CultureInfo.InvariantCulture) + " session families.");
        }

        int index = 2;
        while (used.Contains(SecondaryFamily(index)))
        {
            index++;
        }

        return Result<SessionFamilyId, string>.Success(SecondaryFamily(index));
    }

    private static SessionFamilyId SecondaryFamily(int index) =>
        new("s" + index.ToString(CultureInfo.InvariantCulture));

    private static SideName? ResolveActiveSide(SessionFamilySlot slot) => slot.State switch
    {
        SlotState.HeldHere => SideName.Windows,
        SlotState.HeldElsewhere => slot.HeldBy,
        _ => null,
    };
}
