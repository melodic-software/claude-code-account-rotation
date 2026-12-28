namespace ClaudeCodeAccountRotation.App.Tests;

internal static class RepositoryFiles
{
    public static string Root { get; } = LocateRoot();

    private static string LocateRoot()
    {
        const string Solution = "ClaudeCodeAccountRotation.slnx";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, Solution)))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Could not locate " + Solution);
    }
}
