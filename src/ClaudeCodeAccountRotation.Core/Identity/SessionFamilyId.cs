namespace ClaudeCodeAccountRotation.Core.Identity;

/// <summary>
/// A validated identifier for one independent OAuth session family of an account
/// (for example <c>default</c>, <c>s2</c>, <c>s3</c>). Restricted to lowercase
/// ASCII letters, digits, and hyphens starting with a letter or digit so it is
/// safe as both a path segment and a wire identifier across platforms.
/// </summary>
public readonly record struct SessionFamilyId(string Value)
{
    public const int MaximumLength = 32;

    private static readonly HashSet<string> _reservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>The primary session family stored directly in an account's root folder.</summary>
    public static SessionFamilyId Default { get; } = new("default");

    /// <summary>Whether this identifier names the primary (<c>default</c>) session family.</summary>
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

        string? characterError = ValidateCharacters(value);
        if (characterError is not null)
        {
            return Failure(characterError);
        }

        return _reservedDeviceNames.Contains(value)
            ? Failure("a session family id must not be a reserved device name")
            : Result<SessionFamilyId, string>.Success(new SessionFamilyId(value));
    }

    public override string ToString() => Value;

    private static string? ValidateCharacters(string value)
    {
        foreach (char character in value)
        {
            if (IsAllowedCharacter(character))
            {
                continue;
            }

            if (character is '/' or '\\')
            {
                return "a session family id must not contain a path separator";
            }

            if (character == '.')
            {
                return "a session family id must not contain a dot";
            }

            if (char.IsWhiteSpace(character))
            {
                return "a session family id must not contain whitespace";
            }

            if (char.IsControl(character))
            {
                return "a session family id must not contain a control character";
            }

            return "a session family id holds only lowercase ASCII letters, digits, and hyphens";
        }

        return null;
    }

    private static bool IsStartCharacter(char character) =>
        char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character);

    private static bool IsAllowedCharacter(char character) =>
        IsStartCharacter(character) || character == '-';

    private static Result<SessionFamilyId, string> Failure(string reason) =>
        Result<SessionFamilyId, string>.Failure(reason);
}
