using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.Core.Fleet;

/// <summary>
/// Configurable travel-reserve capacity for an edge host. Zero disables travel
/// reserve checkouts while preserving offline fallback behavior.
/// </summary>
public sealed record TravelReserveConfiguration(int MaxSlots = TravelReserveConfiguration.DefaultMaxSlots)
{
    public const int DefaultMaxSlots = 2;

    public const int MinSlots = 0;

    public const int MaxAllowedSlots = 16;

    public bool IsEnabled => MaxSlots > 0;

    public static bool IsValidMaxSlots(int maxSlots) => maxSlots is >= MinSlots and <= MaxAllowedSlots;

    public static Result<TravelReserveConfiguration, string> Create(int maxSlots) =>
        IsValidMaxSlots(maxSlots)
            ? Result<TravelReserveConfiguration, string>.Success(new TravelReserveConfiguration(maxSlots))
            : Result<TravelReserveConfiguration, string>.Failure(
                "travelReserve.maxSlots must be between 0 and 16 inclusive");
}

/// <summary>Pure domain rules governing travel-reserve checkout eligibility and holder naming.</summary>
public static class TravelReserveRules
{
    public static SideName ReserveSide { get; } = new("reserve");

    public static Result<Unit, string> CanCheckout(SlotState currentState, int activeReserveCount, int maxSlots)
    {
        if (!TravelReserveConfiguration.IsValidMaxSlots(maxSlots))
        {
            return Failure("travel reserve maxSlots must be between 0 and 16 inclusive");
        }

        if (maxSlots == 0)
        {
            return Failure("travel reserve is disabled (maxSlots is 0)");
        }

        if (activeReserveCount < 0)
        {
            return Failure("active reserve count must be non-negative");
        }

        if (activeReserveCount >= maxSlots)
        {
            return Failure("travel reserve is full");
        }

        return currentState switch
        {
            SlotState.Parked => Result<Unit, string>.Success(Unit.Value),
            SlotState.HeldHere => Failure("account is currently live here and cannot be checked out to travel reserve"),
            SlotState.HeldElsewhere => Failure("account is held elsewhere and cannot be checked out to travel reserve"),
            SlotState.InTransit => Failure("account is in transit and cannot be checked out to travel reserve"),
            SlotState.NeverLoggedIn => Failure("account has never been logged in and cannot be checked out to travel reserve"),
            _ => throw new ArgumentOutOfRangeException(nameof(currentState), currentState, null),
        };
    }

    private static Result<Unit, string> Failure(string reason) =>
        Result<Unit, string>.Failure(reason);
}
