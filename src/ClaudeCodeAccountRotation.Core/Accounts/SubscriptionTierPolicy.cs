using System.Collections.Immutable;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.Core.Accounts;

/// <summary>Whether an account may join the rotation under the active tier policy.</summary>
public enum SubscriptionTierVerdict
{
    /// <summary>Nothing on disk says yet what this account is; it joins as "needs login".</summary>
    Unknown,

    /// <summary>An admitted personal consumer subscription tier.</summary>
    Admitted,

    /// <summary>A Team, Enterprise, or non-admitted subscription tier. Never rotated.</summary>
    Refused,
}

/// <summary>
/// Evaluates whether an account's subscription tier is eligible for rotation from
/// the CLI's <c>claude auth status --json</c> and the folder's
/// <c>organizationRateLimitTier</c>. Commercial seats (<c>team</c>,
/// <c>enterprise</c>) are always refused; admitted personal consumer tiers are
/// configurable so new consumer tier names do not require code changes.
/// </summary>
public sealed class SubscriptionTierPolicy
{
    private static readonly ImmutableHashSet<string> _commercialSeats =
        ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, "team", "enterprise");

    private readonly ImmutableHashSet<string> _admittedSubscriptions;
    private readonly ImmutableArray<string> _admittedRateLimitTokens;

    private SubscriptionTierPolicy(List<string> subscriptions, List<string> tokens)
    {
        AdmittedSubscriptionTypes = [.. subscriptions];
        AdmittedRateLimitTierTokens = [.. tokens];
        _admittedSubscriptions = subscriptions.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
        _admittedRateLimitTokens = [.. tokens];
    }

    public SubscriptionTierPolicy(
        IEnumerable<string> admittedSubscriptionTypes,
        IEnumerable<string> admittedRateLimitTierTokens)
    {
        ArgumentNullException.ThrowIfNull(admittedSubscriptionTypes);
        ArgumentNullException.ThrowIfNull(admittedRateLimitTierTokens);

        Result<List<string>, string> subscriptions = ValidateSubscriptions(admittedSubscriptionTypes);
        if (subscriptions.IsFailure)
        {
            throw new ArgumentException(subscriptions.Error, nameof(admittedSubscriptionTypes));
        }

        Result<List<string>, string> tokens = ValidateRateLimitTokens(admittedRateLimitTierTokens);
        if (tokens.IsFailure)
        {
            throw new ArgumentException(tokens.Error, nameof(admittedRateLimitTierTokens));
        }

        AdmittedSubscriptionTypes = [.. subscriptions.Value];
        AdmittedRateLimitTierTokens = [.. tokens.Value];
        _admittedSubscriptions = subscriptions.Value.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
        _admittedRateLimitTokens = [.. tokens.Value];
    }

    public static SubscriptionTierPolicy Default { get; } = new(
        ["max", "ultra"],
        ["claude_max", "claude_ultra"]);

    public IReadOnlyList<string> AdmittedSubscriptionTypes { get; }

    public IReadOnlyList<string> AdmittedRateLimitTierTokens { get; }

    /// <summary>
    /// Validates optional custom tier allowlists without throwing, falling back
    /// to <see cref="Default"/> for any omitted list and refusing empty lists,
    /// blank entries, or commercial seat tiers (<c>team</c>, <c>enterprise</c>).
    /// </summary>
    public static Result<SubscriptionTierPolicy, string> Create(
        IReadOnlyList<string>? admittedSubscriptionTypes,
        IReadOnlyList<string>? admittedRateLimitTierTokens)
    {
        if (admittedSubscriptionTypes is null && admittedRateLimitTierTokens is null)
        {
            return Result<SubscriptionTierPolicy, string>.Success(Default);
        }

        Result<List<string>, string> subscriptions = ValidateSubscriptions(
            admittedSubscriptionTypes ?? Default.AdmittedSubscriptionTypes);
        if (subscriptions.IsFailure)
        {
            return Result<SubscriptionTierPolicy, string>.Failure(subscriptions.Error);
        }

        Result<List<string>, string> tokens = ValidateRateLimitTokens(
            admittedRateLimitTierTokens ?? Default.AdmittedRateLimitTierTokens);
        if (tokens.IsFailure)
        {
            return Result<SubscriptionTierPolicy, string>.Failure(tokens.Error);
        }

        return Result<SubscriptionTierPolicy, string>.Success(new SubscriptionTierPolicy(subscriptions.Value, tokens.Value));
    }

    /// <summary>
    /// Judges an account from whatever evidence exists. Both arguments may be
    /// null (a folder that has never been logged in), which is
    /// <see cref="SubscriptionTierVerdict.Unknown"/>: the account joins the
    /// roster and the tier is judged again once it has a login to read.
    /// </summary>
    public (SubscriptionTierVerdict Verdict, string? Reason) Evaluate(ClaudeAuthStatus? status, OAuthAccountBlock? account)
    {
        if (status is { LoggedIn: true, SubscriptionType: string subscription } && !string.IsNullOrWhiteSpace(subscription))
        {
            string trimmed = subscription.Trim();
            if (_commercialSeats.Contains(trimmed))
            {
                return (
                    SubscriptionTierVerdict.Refused,
                    "that account reports a \"" + trimmed + "\" subscription; Team and Enterprise seats are never rotated");
            }

            if (_admittedSubscriptions.Contains(trimmed))
            {
                return (SubscriptionTierVerdict.Admitted, null);
            }

            string allowed = string.Join(", ", AdmittedSubscriptionTypes);
            return (
                SubscriptionTierVerdict.Refused,
                "that account reports a \"" + trimmed + "\" subscription; only admitted consumer tiers (" + allowed + ") are rotated, and a Team or Enterprise seat never is");
        }

        if (account?.OrganizationRateLimitTier is string tier)
        {
            if (ContainsCommercialSeatToken(tier))
            {
                return (
                    SubscriptionTierVerdict.Refused,
                    "that account reports a \"" + tier.Trim() + "\" rate-limit tier; Team and Enterprise seats are never rotated");
            }

            if (MatchesRateLimitToken(tier))
            {
                return (SubscriptionTierVerdict.Admitted, null);
            }
        }

        return (SubscriptionTierVerdict.Unknown, null);
    }

    private bool MatchesRateLimitToken(string tier) =>
        _admittedRateLimitTokens.Any(token => tier.Contains(token, StringComparison.OrdinalIgnoreCase));

    private static Result<List<string>, string> ValidateSubscriptions(IEnumerable<string> values)
    {
        Result<List<string>, string> normalized = NormalizeEntries(values, "admittedSubscriptionTiers");
        if (normalized.IsFailure)
        {
            return normalized;
        }

        return normalized.Value.Exists(static tier => _commercialSeats.Contains(tier))
            ? Result<List<string>, string>.Failure("Team and Enterprise seats cannot be admitted to rotation.")
            : normalized;
    }

    private static Result<List<string>, string> ValidateRateLimitTokens(IEnumerable<string> values)
    {
        Result<List<string>, string> normalized = NormalizeEntries(values, "admittedRateLimitTiers");
        if (normalized.IsFailure)
        {
            return normalized;
        }

        return normalized.Value.Exists(ContainsCommercialSeatToken)
            ? Result<List<string>, string>.Failure("Team and Enterprise rate-limit tiers cannot be admitted to rotation.")
            : normalized;
    }

    private static bool ContainsCommercialSeatToken(string token) =>
        _commercialSeats.Any(seat => token.Contains(seat, StringComparison.OrdinalIgnoreCase));

    private static Result<List<string>, string> NormalizeEntries(IEnumerable<string> values, string fieldName)
    {
        List<string> normalized = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return Result<List<string>, string>.Failure(fieldName + " entries must be non-empty.");
            }

            string trimmed = raw.Trim();
            if (seen.Add(trimmed))
            {
                normalized.Add(trimmed);
            }
        }

        return normalized.Count == 0
            ? Result<List<string>, string>.Failure(fieldName + " must specify at least one admitted entry.")
            : Result<List<string>, string>.Success(normalized);
    }
}
