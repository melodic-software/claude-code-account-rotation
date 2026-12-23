namespace ClaudeCodeAccountRotation.App.Tests.Adapters;

internal static class RequiredTool
{
    private const string RequireVariable = "CCAR_REQUIRE_REAL_CLI_TESTS";

    public static string OnPath(string name)
    {
        string? path = Find(name);
        if (path is null)
        {
            Assert.False(Environment.GetEnvironmentVariable(RequireVariable) == "1", name + " is not on PATH, and " + RequireVariable + "=1 says these tests must run");
            Assert.Skip(name + " is not on PATH");
        }

        return path;
    }

    private static string? Find(string name)
    {
        string[] names = OperatingSystem.IsWindows() ? [name + ".exe", name + ".cmd"] : [name];
        foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (string candidate in names)
            {
                string path = Path.Combine(directory, candidate);
                if (File.Exists(path))
                {
                    return path;
                }
            }
        }

        return null;
    }
}
