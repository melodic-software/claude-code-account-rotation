namespace ClaudeCodeAccountRotation.Core.Accounts;

public static class BrowserProfileDirectory
{
    private const int MaximumLength = 255;

    private static readonly System.Buffers.SearchValues<char> _refused = System.Buffers.SearchValues.Create("/\\<>:\"|?*");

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

    internal static bool IsReservedDeviceName(string name) => SegmentCharacters.IsReservedDeviceName(name);

    private static Result<string, string> Failure(string reason) =>
        Result<string, string>.Failure("a browser profile directory must be a single directory name such as \"Profile 3\"; this one " + reason);
}
