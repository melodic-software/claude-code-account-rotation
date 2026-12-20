using System.Globalization;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Switching;

/// <summary>
/// Summary of all OAuth session families discovered for one account.
/// </summary>
public sealed record SessionFamilySummary(
    int TotalCount,
    int ParkedCount,
    IReadOnlyList<SideName> ActiveHolders,
    IReadOnlyList<SessionFamilySlot> Families)
{
    /// <summary>True when the account is active on two or more targets concurrently.</summary>
    public bool IsMultiActive => ActiveHolders.Count >= 2;
}

/// <summary>
/// Verdict of evaluating whether an account can be assigned to a target side
/// given its current session family slots.
/// </summary>
public enum MultiSessionAssignmentKind
{
    /// <summary>A free parked session family exists and can be switched immediately.</summary>
    UseParkedFamily,

    /// <summary>The account is already live on the requested target side.</summary>
    AlreadyActiveOnTarget,

    /// <summary>
    /// Every existing session family is held on other target(s); assigning this
    /// target requires minting an independent additional session login.
    /// </summary>
    NeedsAdditionalSession,

    /// <summary>A session family for this account is currently in transit.</summary>
    BlockedInTransit,

    /// <summary>The account has no logged-in or parked session family.</summary>
    NoCredentials,
}

/// <summary>
/// Pure result of <see cref="MultiSessionPolicy.EvaluateAssignment"/>.
/// </summary>
public sealed record MultiSessionAssignmentDecision(
    MultiSessionAssignmentKind Kind,
    SessionFamilyId? SelectedFamily,
    IReadOnlyList<SideName> ActiveHolders);

/// <summary>
/// Pure domain rules governing <c>1..N</c> independent single-holder OAuth
/// session families per account. Nothing here touches the file system or network.
/// </summary>
public static class MultiSessionPolicy
{
    /// <summary>Maximum concurrent session families permitted for one account.</summary>
    public const int MaxFamiliesPerAccount = 8;

    /// <summary>
    /// Computes aggregate family counts, deduplicated active holders, and
    /// multi-active status from the account's session family slots.
    /// </summary>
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

        IReadOnlyList<SideName> holders = OrderHolders(holderSet);
        IReadOnlyList<SessionFamilySlot> orderedFamilies = [.. populated.OrderBy(static s => s.Id.IsDefault ? 0 : 1)
            .ThenBy(static s => s.Id.Value, StringComparer.Ordinal)];

        return new SessionFamilySummary(orderedFamilies.Count, parkedCount, holders, orderedFamilies);
    }

    /// <summary>
    /// Decides whether assigning an account to <paramref name="targetSide"/> can
    /// proceed immediately with a free parked family, is already active on
    /// <paramref name="targetSide"/>, is blocked in transit, needs an additional
    /// session login, or has no credentials at all.
    /// </summary>
    public static MultiSessionAssignmentDecision EvaluateAssignment(
        IReadOnlyList<SessionFamilySlot> slots,
        SideName targetSide)
    {
        ArgumentNullException.ThrowIfNull(slots);
        SessionFamilySummary summary = Summarize(slots);

        if (summary.ActiveHolders.Contains(targetSide))
        {
            return new MultiSessionAssignmentDecision(
                MultiSessionAssignmentKind.AlreadyActiveOnTarget,
                SelectedFamily: null,
                summary.ActiveHolders);
        }

        SessionFamilySlot? free = summary.Families.FirstOrDefault(static slot => slot.State == SlotState.Parked);
        if (free is not null)
        {
            return new MultiSessionAssignmentDecision(
                MultiSessionAssignmentKind.UseParkedFamily,
                SelectedFamily: free.Id,
                summary.ActiveHolders);
        }

        if (summary.Families.Any(static slot => slot.State == SlotState.InTransit))
        {
            return new MultiSessionAssignmentDecision(
                MultiSessionAssignmentKind.BlockedInTransit,
                SelectedFamily: null,
                summary.ActiveHolders);
        }

        if (summary.ActiveHolders.Count > 0)
        {
            return new MultiSessionAssignmentDecision(
                MultiSessionAssignmentKind.NeedsAdditionalSession,
                SelectedFamily: null,
                summary.ActiveHolders);
        }

        return new MultiSessionAssignmentDecision(
            MultiSessionAssignmentKind.NoCredentials,
            SelectedFamily: null,
            summary.ActiveHolders);
    }

    /// <summary>
    /// Allocates the next automatic secondary session family id (<c>s2</c>,
    /// <c>s3</c>, ...) when the account is below <see cref="MaxFamiliesPerAccount"/>,
    /// or fails when the cap has been reached.
    /// </summary>
    public static Result<SessionFamilyId, string> AllocateNextFamilyId(IEnumerable<SessionFamilyId> existing)
    {
        ArgumentNullException.ThrowIfNull(existing);
        HashSet<string> used = new(StringComparer.Ordinal);
        foreach (SessionFamilyId id in existing)
        {
            used.Add(id.Value);
        }

        int occupiedCount = used.Contains(SessionFamilyId.Default.Value)
            ? used.Count
            : used.Count + 1;
        if (occupiedCount >= MaxFamiliesPerAccount)
        {
            return Result<SessionFamilyId, string>.Failure(
                "An account supports at most " + MaxFamiliesPerAccount.ToString(CultureInfo.InvariantCulture) + " session families.");
        }

        for (int index = 2; index <= MaxFamiliesPerAccount + 1; index++)
        {
            string candidate = "s" + index.ToString(CultureInfo.InvariantCulture);
            if (!used.Contains(candidate))
            {
                return Result<SessionFamilyId, string>.Success(new SessionFamilyId(candidate));
            }
        }

        return Result<SessionFamilyId, string>.Failure(
            "An account supports at most " + MaxFamiliesPerAccount.ToString(CultureInfo.InvariantCulture) + " session families.");
    }

    private static SideName? ResolveActiveSide(SessionFamilySlot slot) => slot.State switch
    {
        SlotState.HeldHere => SideName.Windows,
        SlotState.HeldElsewhere => slot.HeldBy,
        _ => null,
    };

    private static List<SideName> OrderHolders(HashSet<SideName> holderSet)
    {
        List<SideName> ordered = [];
        if (holderSet.Contains(SideName.Windows))
        {
            ordered.Add(SideName.Windows);
        }

        foreach (SideName peer in holderSet
            .Where(static side => side != SideName.Windows)
            .OrderBy(static side => side.Value, StringComparer.Ordinal))
        {
            ordered.Add(peer);
        }

        return ordered;
    }
}
