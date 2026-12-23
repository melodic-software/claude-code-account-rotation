namespace ClaudeCodeAccountRotation.Core.Identity;

public readonly record struct AccountEmail(string Value)
{
    private const int MinimumLength = 3;
    private const int MaximumLength = 254;

    public static Result<AccountEmail, string> Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        string trimmed = value.Trim();

        if (trimmed.Length is < MinimumLength or > MaximumLength)
        {
            return Failure("an account e-mail is 3 to 254 characters long");
        }

        int atCount = trimmed.Count(static character => character == '@');
        if (atCount != 1)
        {
            return Failure("an account e-mail contains exactly one @");
        }

        foreach (char character in trimmed)
        {
            if (IsAdmitted(character))
            {
                continue;
            }

            if (char.IsWhiteSpace(character))
            {
                return Failure("an account e-mail contains no whitespace");
            }

            if (character is '/' or '\\')
            {
                return Failure("an account e-mail contains no path separator");
            }

            if (char.IsControl(character))
            {
                return Failure("an account e-mail contains no control character");
            }

            return Failure("an account e-mail holds only letters, digits, and . _ - + @");
        }

        // Trailing dots in Windows paths: https://learn.microsoft.com/en-us/dotnet/standard/io/file-path-formats#trim-characters
        if (trimmed.StartsWith('.') || trimmed.EndsWith('.'))
        {
            return Failure("an account e-mail does not begin or end with a dot");
        }

        return Result<AccountEmail, string>.Success(new AccountEmail(trimmed.ToLowerInvariant()));
    }

    // cmd.exe special characters: https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/cmd
    private static bool IsAdmitted(char character) =>
        char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' or '+' or '@';

    public override string ToString() => Value;

    private static Result<AccountEmail, string> Failure(string reason) => Result<AccountEmail, string>.Failure(reason);
}
