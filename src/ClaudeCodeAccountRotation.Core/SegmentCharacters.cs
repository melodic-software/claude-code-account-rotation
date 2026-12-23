namespace ClaudeCodeAccountRotation.Core;

/// <summary>Names the first character that keeps a value from being a safe single-segment identifier.</summary>
internal static class SegmentCharacters
{
    public static string? FirstError(string value, string subject, Func<char, bool> isAllowed, string allowedDescription)
    {
        foreach (char character in value)
        {
            if (isAllowed(character))
            {
                continue;
            }

            return subject + character switch
            {
                '/' or '\\' => " must not contain a path separator",
                '.' => " must not contain a dot",
                _ when char.IsWhiteSpace(character) => " must not contain whitespace",
                _ when char.IsControl(character) => " must not contain a control character",
                _ => " holds only " + allowedDescription,
            };
        }

        return null;
    }
}
