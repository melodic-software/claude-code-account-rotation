namespace ClaudeCodeAccountRotation.Core;

internal static class SegmentCharacters
{
    // Superscript digits in Win32 device names: https://learn.microsoft.com/en-us/windows/win32/fileio/naming-a-file#naming-conventions
    private static readonly HashSet<string> _reservedDeviceNames =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    ];

    public static bool IsReservedDeviceName(string name) => _reservedDeviceNames.Contains(name);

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
