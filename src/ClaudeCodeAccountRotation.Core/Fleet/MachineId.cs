namespace ClaudeCodeAccountRotation.Core.Fleet;

/// <summary>
/// A validated, single-segment identifier for one physical or virtual host in a
/// fleet. Restricted to lowercase ASCII letters, digits, hyphens, and underscores
/// so it is safe as both a path segment and a wire identifier across platforms.
/// </summary>
public readonly record struct MachineId(string Value)
{
    public const int MaximumLength = 64;

    private static readonly HashSet<string> _reservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static MachineId Local { get; } = new("local");

    public static Result<MachineId, string> Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length == 0)
        {
            return Failure("a machine id must not be empty");
        }

        if (value.Trim().Length != value.Length)
        {
            return Failure("a machine id must not contain leading or trailing whitespace");
        }

        if (value.Length > MaximumLength)
        {
            return Failure("a machine id is at most 64 characters long");
        }

        string? characterError = ValidateCharacters(value);
        if (characterError is not null)
        {
            return Failure(characterError);
        }

        if (!IsEdgeCharacter(value[0]) || !IsEdgeCharacter(value[^1]))
        {
            return Failure("a machine id must not begin or end with a hyphen or underscore");
        }

        return _reservedDeviceNames.Contains(value)
            ? Failure("a machine id must not be a reserved device name")
            : Result<MachineId, string>.Success(new MachineId(value));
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
                return "a machine id must not contain a path separator";
            }

            if (character == '.')
            {
                return "a machine id must not contain a dot";
            }

            if (char.IsWhiteSpace(character))
            {
                return "a machine id must not contain whitespace";
            }

            if (char.IsControl(character))
            {
                return "a machine id must not contain a control character";
            }

            return "a machine id holds only lowercase ASCII letters, digits, hyphens, and underscores";
        }

        return null;
    }

    private static bool IsEdgeCharacter(char character) =>
        char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character);

    private static bool IsAllowedCharacter(char character) =>
        IsEdgeCharacter(character) || character is '-' or '_';

    private static Result<MachineId, string> Failure(string reason) =>
        Result<MachineId, string>.Failure(reason);
}
