namespace ClaudeCodeAccountRotation.Core.Accounts;

public static class BrowserProfileDirectory
{
    private const int MaximumLength = 255;

    private static readonly System.Buffers.SearchValues<char> _refused = System.Buffers.SearchValues.Create("/\\<>:\"|?*");

    // Superscript digits in Win32 device names: https://learn.microsoft.com/en-us/windows/win32/fileio/naming-a-file#naming-conventions
    private static readonly HashSet<string> _reservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    public static Result<string, string> Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length == 0 || value.Trim().Length != value.Length)
        {
            return Failure("carries leading or trailing whitespace");
        }

        if (value.Length > MaximumLength)
        {
            return Failure("is longer than any directory name");
        }

        if (value.AsSpan().IndexOfAny(_refused) >= 0)
        {
            return Failure("contains a path separator or a character no directory name can hold");
        }

        if (value.Any(char.IsControl))
        {
            return Failure("contains a control character");
        }

        if (value.EndsWith('.'))
        {
            return Failure("is a dot-segment or ends in a dot");
        }

        // Win32 device names with an extension: https://learn.microsoft.com/en-us/windows/win32/fileio/naming-a-file#naming-conventions
        int dot = value.IndexOf('.', StringComparison.Ordinal);
        string stem = dot < 0 ? value : value[..dot];
        return IsReservedDeviceName(stem)
            ? Failure("is a reserved device name")
            : Result<string, string>.Success(value);
    }

    internal static bool IsReservedDeviceName(string name) => _reservedDeviceNames.Contains(name);

    private static Result<string, string> Failure(string reason) =>
        Result<string, string>.Failure("a browser profile directory must be a single directory name such as \"Profile 3\"; this one " + reason);
}
