using ClaudeCodeAccountRotation.Core.Accounts;

namespace ClaudeCodeAccountRotation.Core.Identity;

public readonly record struct SessionFamilyId(string Value)
{
    public const int MaximumLength = 32;

    public static SessionFamilyId Default { get; } = new("default");

    public bool IsDefault => string.Equals(Value, Default.Value, StringComparison.Ordinal);

    public static Result<SessionFamilyId, string> Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length == 0)
        {
            return Failure("a session family id must not be empty");
        }

        if (value.Trim().Length != value.Length)
        {
            return Failure("a session family id must not contain leading or trailing whitespace");
        }

        if (value.Length > MaximumLength)
        {
            return Failure("a session family id is at most 32 characters long");
        }

        if (!IsStartCharacter(value[0]))
        {
            return Failure("a session family id must begin with a lowercase ASCII letter or digit");
        }

        string? characterError = SegmentCharacters.FirstError(value, "a session family id", IsAllowedCharacter, "lowercase ASCII letters, digits, and hyphens");
        if (characterError is not null)
        {
            return Failure(characterError);
        }

        return BrowserProfileDirectory.IsReservedDeviceName(value)
            ? Failure("a session family id must not be a reserved device name")
            : Result<SessionFamilyId, string>.Success(new SessionFamilyId(value));
    }

    public override string ToString() => Value;

    private static bool IsStartCharacter(char character) =>
        char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character);

    private static bool IsAllowedCharacter(char character) =>
        IsStartCharacter(character) || character == '-';

    private static Result<SessionFamilyId, string> Failure(string reason) =>
        Result<SessionFamilyId, string>.Failure(reason);
}
