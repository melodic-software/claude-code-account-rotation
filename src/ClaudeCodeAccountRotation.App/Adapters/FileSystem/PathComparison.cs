namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal static class PathComparison
{
    public static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static bool Same(string first, string second) => string.Equals(first, second, Comparison);

    public static bool Contains(string parent, string child) =>
        child.StartsWith(parent + Path.DirectorySeparatorChar, Comparison);
}
