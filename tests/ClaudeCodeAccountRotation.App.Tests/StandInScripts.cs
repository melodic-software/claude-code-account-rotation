namespace ClaudeCodeAccountRotation.App.Tests;

[CollectionDefinition(DisableParallelization = true)]
public sealed class ProcessEnvironment;

internal static class StandInScripts
{
    private const string Launcher = "stand-in.sh";

    public const string MonotonicNanoseconds =
        "$(perl -MTime::HiRes=clock_gettime,CLOCK_MONOTONIC -e 'printf \"%.0f\", clock_gettime(CLOCK_MONOTONIC) * 1e9')";

    // ETXTBSY while another process holds a script open for writing: https://man7.org/linux/man-pages/man2/execve.2.html
    internal static string WriteShell(string path, string body)
    {
        File.WriteAllText(BodyPath(path), body);
        return path;
    }

    internal static string BodyPath(string path)
    {
        if (!File.Exists(path))
        {
            File.CreateSymbolicLink(path, Path.Combine(AppContext.BaseDirectory, Launcher));
        }

        return path + ".script";
    }
}
