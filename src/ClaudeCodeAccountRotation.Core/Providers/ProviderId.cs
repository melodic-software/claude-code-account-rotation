namespace ClaudeCodeAccountRotation.Core.Providers;

/// <summary>
/// A normalized provider slug (<c>a-z</c>, <c>0-9</c>, and <c>-</c>) identifying
/// which CLI or service family an account or credential belongs to.
/// </summary>
public readonly record struct ProviderId(string Value)
{
    public const int MaximumLength = 64;

    public static ProviderId ClaudeCode { get; } = new("claude-code");

    public static Result<ProviderId, string> Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length == 0)
        {
            return Failure("a provider id must not be empty");
        }

        if (value.Trim().Length != value.Length)
        {
            return Failure("a provider id must not contain leading or trailing whitespace");
        }

        if (value.Length > MaximumLength)
        {
            return Failure("a provider id is at most 64 characters long");
        }

        if (value.Any(static character => !IsSlugCharacter(character)))
        {
            return Failure("a provider id holds only lowercase ASCII letters, digits, and hyphens");
        }

        if (value.StartsWith('-') || value.EndsWith('-'))
        {
            return Failure("a provider id must not begin or end with a hyphen");
        }

        return Result<ProviderId, string>.Success(new ProviderId(value));
    }

    public override string ToString() => Value;

    private static bool IsSlugCharacter(char character) =>
        char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '-';

    private static Result<ProviderId, string> Failure(string reason) =>
        Result<ProviderId, string>.Failure(reason);
}
