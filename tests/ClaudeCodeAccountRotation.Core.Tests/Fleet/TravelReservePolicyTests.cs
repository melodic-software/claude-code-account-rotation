using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.Core.Tests.Fleet;

public sealed class TravelReservePolicyTests
{
    [Fact]
    public void DefaultConfigurationAllowsTwoSlotsAndIsEnabled()
    {
        TravelReserveConfiguration config = new();

        config.MaxSlots.ShouldBe(2);
        config.IsEnabled.ShouldBeTrue();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(16, true)]
    public void CreateAcceptsValidSlotBounds(int maxSlots, bool expectedEnabled)
    {
        Result<TravelReserveConfiguration, string> result = TravelReserveConfiguration.Create(maxSlots);

        result.IsSuccess.ShouldBeTrue();
        result.Value.MaxSlots.ShouldBe(maxSlots);
        result.Value.IsEnabled.ShouldBe(expectedEnabled);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(-10)]
    [InlineData(17)]
    [InlineData(100)]
    public void CreateRefusesOutOfRangeSlotBounds(int maxSlots)
    {
        Result<TravelReserveConfiguration, string> result = TravelReserveConfiguration.Create(maxSlots);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldContain("0");
        result.Error.ShouldContain("16");
    }

    [Fact]
    public void ReserveSideUsesCanonicalReserveSlug()
    {
        TravelReserveRules.ReserveSide.ShouldBe(new SideName("reserve"));
        TravelReserveRules.ReserveSide.Value.ShouldBe("reserve");
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    [InlineData(15, 16)]
    public void CanCheckoutSucceedsForParkedSlotBelowCapacity(int activeCount, int maxSlots)
    {
        TravelReserveRules.CanCheckout(SlotState.Parked, activeCount, maxSlots).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void CanCheckoutRefusesWhenTravelReserveIsDisabled()
    {
        Result<Unit, string> result = TravelReserveRules.CanCheckout(SlotState.Parked, activeReserveCount: 0, maxSlots: 0);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldContain("disabled");
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 2)]
    public void CanCheckoutRefusesWhenReserveIsFull(int activeCount, int maxSlots)
    {
        Result<Unit, string> result = TravelReserveRules.CanCheckout(SlotState.Parked, activeCount, maxSlots);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldContain("full");
    }

    [Theory]
    [InlineData(-1, 2)]
    [InlineData(0, -1)]
    [InlineData(0, 17)]
    public void CanCheckoutRefusesInvalidCountsOrBounds(int activeCount, int maxSlots)
    {
        TravelReserveRules.CanCheckout(SlotState.Parked, activeCount, maxSlots).IsFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData(SlotState.HeldHere, "live")]
    [InlineData(SlotState.HeldElsewhere, "elsewhere")]
    [InlineData(SlotState.InTransit, "transit")]
    [InlineData(SlotState.NeverLoggedIn, "logged in")]
    public void CanCheckoutRefusesEveryNonParkedSlotState(SlotState state, string expectedReasonFragment)
    {
        Result<Unit, string> result = TravelReserveRules.CanCheckout(state, activeReserveCount: 0, maxSlots: 2);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldContain(expectedReasonFragment);
    }

    [Fact]
    public void CanCheckoutFailsClosedOnUnknownSlotState()
    {
        var unknown = (SlotState)999;

        Should.Throw<ArgumentOutOfRangeException>(() => TravelReserveRules.CanCheckout(unknown, 0, 2));
    }

    [Fact]
    public void LeaseMapsToHolderRecordUnderReserveSideAndHolderMachine()
    {
        AccountEmail email = AccountEmail.Parse("travel@example.com").Value;
        MachineId laptop = MachineId.Parse("laptop-1").Value;
        var fingerprint = RefreshTokenFingerprint.FromRefreshToken("reserve-token");
        DateTimeOffset checkedOutAt = new(2026, 12, 20, 4, 30, 0, TimeSpan.Zero);

        TravelReserveLease lease = new(email, laptop, fingerprint, checkedOutAt);
        var holder = lease.ToHolderRecord();

        holder.Side.ShouldBe(TravelReserveRules.ReserveSide);
        holder.Fingerprint.ShouldBe(fingerprint);
        holder.Since.ShouldBe(checkedOutAt);
        holder.Machine.ShouldBe(laptop);
        holder.Target(MachineId.Local).Slug.ShouldBe("laptop-1/reserve");
    }
}
