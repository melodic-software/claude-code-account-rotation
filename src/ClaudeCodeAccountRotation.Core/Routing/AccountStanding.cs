using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.Core.Routing;

public sealed record AccountStanding(
    AccountEmail Email,
    bool IsLive,
    bool IsPaused,
    bool HasCredentials,
    UsageSnapshot? Latest = null,
    DateTimeOffset? LoginExpiresAt = null,
    bool HeldElsewhere = false,
    SubscriptionStatus SubscriptionStatus = SubscriptionStatus.Active);
