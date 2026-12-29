namespace ClaudeCodeAccountRotation.Core.Accounts;

public enum SubscriptionStatus
{
    Active = 0,
    OnHold = 1,
    Canceled = 2,
}

public static class SubscriptionStatuses
{
    public const string ActiveWire = "active";
    public const string OnHoldWire = "on_hold";
    public const string CanceledWire = "canceled";

    public static string ToWire(SubscriptionStatus status) => status switch
    {
        SubscriptionStatus.Active => ActiveWire,
        SubscriptionStatus.OnHold => OnHoldWire,
        SubscriptionStatus.Canceled => CanceledWire,
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    public static SubscriptionStatus? TryParse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            ActiveWire => SubscriptionStatus.Active,
            OnHoldWire or "on-hold" => SubscriptionStatus.OnHold,
            CanceledWire or "cancelled" => SubscriptionStatus.Canceled,
            _ => null,
        };
    }

    public static SubscriptionStatus ParseOrDefault(string? value) =>
        TryParse(value) ?? SubscriptionStatus.Active;
}
