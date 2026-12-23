using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.Core.Tests.Switching;

public sealed class MultiSessionPolicyTests
{
    private static readonly SessionFamilyId _s2 = SessionFamilyId.Parse("s2").Value;
    private static readonly SessionFamilyId _s3 = SessionFamilyId.Parse("s3").Value;

    [Fact]
    public void SummarizeComputesCountsHoldersAndMultiActiveFlag()
    {
        SessionFamilySlot[] slots =
        [
            new(SessionFamilyId.Default, SlotState.HeldHere, SideName.Windows),
            new(_s2, SlotState.HeldElsewhere, SideName.Wsl),
            new(_s3, SlotState.Parked),
        ];

        SessionFamilySummary summary = MultiSessionPolicy.Summarize(slots);

        summary.TotalCount.ShouldBe(3);
        summary.ParkedCount.ShouldBe(1);
        summary.ActiveHolders.ShouldBe([SideName.Windows, SideName.Wsl]);
        summary.IsMultiActive.ShouldBeTrue();
    }

    [Fact]
    public void SummarizeIgnoresNeverLoggedInSlots()
    {
        SessionFamilySlot[] slots = [new(SessionFamilyId.Default, SlotState.NeverLoggedIn)];

        SessionFamilySummary summary = MultiSessionPolicy.Summarize(slots);

        summary.TotalCount.ShouldBe(0);
        summary.ParkedCount.ShouldBe(0);
        summary.ActiveHolders.ShouldBeEmpty();
        summary.IsMultiActive.ShouldBeFalse();
    }

    [Fact]
    public void EvaluateAssignmentSelectsFreeParkedFamilyEvenWhenOtherSideHoldsDefault()
    {
        SessionFamilySlot[] slots =
        [
            new(SessionFamilyId.Default, SlotState.HeldHere, SideName.Windows),
            new(_s2, SlotState.Parked),
        ];

        MultiSessionAssignmentDecision decision = MultiSessionPolicy.EvaluateAssignment(slots, SideName.Wsl);

        decision.Kind.ShouldBe(MultiSessionAssignmentKind.UseParkedFamily);
        decision.SelectedFamily.ShouldBe(_s2);
        decision.ActiveHolders.ShouldBe([SideName.Windows]);
    }

    [Fact]
    public void EvaluateAssignmentPrefersDefaultFamilyWhenBothDefaultAndSecondaryAreParked()
    {
        SessionFamilySlot[] slots =
        [
            new(_s2, SlotState.Parked),
            new(SessionFamilyId.Default, SlotState.Parked),
        ];

        MultiSessionAssignmentDecision decision = MultiSessionPolicy.EvaluateAssignment(slots, SideName.Windows);

        decision.Kind.ShouldBe(MultiSessionAssignmentKind.UseParkedFamily);
        decision.SelectedFamily.ShouldBe(SessionFamilyId.Default);
    }

    [Fact]
    public void EvaluateAssignmentReturnsNeedsAdditionalSessionWhenOtherSideHoldsOnlyFamily()
    {
        SessionFamilySlot[] slots =
        [
            new(SessionFamilyId.Default, SlotState.HeldElsewhere, SideName.Wsl),
        ];

        MultiSessionAssignmentDecision decision = MultiSessionPolicy.EvaluateAssignment(slots, SideName.Windows);

        decision.Kind.ShouldBe(MultiSessionAssignmentKind.NeedsAdditionalSession);
        decision.SelectedFamily.ShouldBeNull();
        decision.ActiveHolders.ShouldBe([SideName.Wsl]);
    }

    [Fact]
    public void EvaluateAssignmentReturnsAlreadyActiveWhenTargetAlreadyHoldsAFamily()
    {
        SessionFamilySlot[] slots =
        [
            new(SessionFamilyId.Default, SlotState.HeldHere, SideName.Windows),
            new(_s2, SlotState.HeldElsewhere, SideName.Wsl),
        ];

        MultiSessionAssignmentDecision decision = MultiSessionPolicy.EvaluateAssignment(slots, SideName.Wsl);

        decision.Kind.ShouldBe(MultiSessionAssignmentKind.AlreadyActiveOnTarget);
        decision.SelectedFamily.ShouldBeNull();
    }

    [Fact]
    public void EvaluateAssignmentReturnsBlockedInTransitWhenOnlyFamilyIsInTransit()
    {
        SessionFamilySlot[] slots =
        [
            new(SessionFamilyId.Default, SlotState.InTransit, SideName.Wsl),
        ];

        MultiSessionAssignmentDecision decision = MultiSessionPolicy.EvaluateAssignment(slots, SideName.Windows);

        decision.Kind.ShouldBe(MultiSessionAssignmentKind.BlockedInTransit);
    }

    [Fact]
    public void AllocateNextFamilyIdGeneratesLowestAvailableAndEnforcesCap()
    {
        MultiSessionPolicy.AllocateNextFamilyId([SessionFamilyId.Default]).Value.Value.ShouldBe("s2");
        MultiSessionPolicy.AllocateNextFamilyId([SessionFamilyId.Default, _s2]).Value.Value.ShouldBe("s3");
        MultiSessionPolicy.AllocateNextFamilyId([SessionFamilyId.Default, _s3]).Value.Value.ShouldBe("s2");

        List<SessionFamilyId> full = [SessionFamilyId.Default];
        for (int index = 2; index <= MultiSessionPolicy.MaxFamiliesPerAccount; index++)
        {
            full.Add(SessionFamilyId.Parse($"s{index}").Value);
        }

        Result<SessionFamilyId, string> capped = MultiSessionPolicy.AllocateNextFamilyId(full);
        capped.IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void SummarizeListsWindowsFirstThenOtherHoldersByName()
    {
        SideName linux = new("linux");
        SessionFamilySlot[] slots =
        [
            new(SessionFamilyId.Default, SlotState.HeldElsewhere, SideName.Wsl),
            new(_s2, SlotState.HeldElsewhere, linux),
            new(_s3, SlotState.HeldHere, SideName.Windows),
        ];

        MultiSessionPolicy.Summarize(slots).ActiveHolders.ShouldBe([SideName.Windows, linux, SideName.Wsl]);
    }

    [Fact]
    public void AllocateNextFamilyIdCountsTheDefaultFamilyWhenItIsNotListed()
    {
        SessionFamilyId[] secondaries = [.. Enumerable.Range(2, MultiSessionPolicy.MaxFamiliesPerAccount - 1)
            .Select(static index => SessionFamilyId.Parse($"s{index}").Value)];

        MultiSessionPolicy.AllocateNextFamilyId([]).Value.Value.ShouldBe("s2");
        MultiSessionPolicy.AllocateNextFamilyId(secondaries[..^1]).Value.ShouldBe(secondaries[^1]);
        MultiSessionPolicy.AllocateNextFamilyId(secondaries).Error.ShouldBe("An account supports at most 8 session families.");
    }

    [Fact]
    public void EvaluateAssignmentDoesNotTreatRemoteMachineSideAsAlreadyActiveLocally()
    {
        MachineId remoteMachine = MachineId.Parse("laptop-01").Value;
        SessionFamilySlot[] slots =
        [
            new(SessionFamilyId.Default, SlotState.HeldElsewhere, SideName.Windows, HeldByMachine: remoteMachine),
            new(_s2, SlotState.HeldElsewhere, SideName.Wsl, HeldByMachine: remoteMachine),
        ];

        MultiSessionAssignmentDecision wslDecision = MultiSessionPolicy.EvaluateAssignment(slots, SideName.Wsl);
        wslDecision.Kind.ShouldBe(MultiSessionAssignmentKind.NeedsAdditionalSession);
        wslDecision.SelectedFamily.ShouldBeNull();

        MultiSessionAssignmentDecision winDecision = MultiSessionPolicy.EvaluateAssignment(slots, SideName.Windows);
        winDecision.Kind.ShouldBe(MultiSessionAssignmentKind.NeedsAdditionalSession);
        winDecision.SelectedFamily.ShouldBeNull();
    }
}
