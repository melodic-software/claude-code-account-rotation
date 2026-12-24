namespace ClaudeCodeAccountRotation.App.Tests;

// ETXTBSY while another process holds a script open for writing: https://man7.org/linux/man-pages/man2/execve.2.html
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class StandInScripts
{
    public const string Name = "stand-in scripts";

    private StandInScripts()
    {
    }

    public const string MonotonicNanoseconds =
        "$(perl -MTime::HiRes=clock_gettime,CLOCK_MONOTONIC -e 'printf \"%.0f\", clock_gettime(CLOCK_MONOTONIC) * 1e9')";

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    internal static string WriteShell(string path, string body)
    {
        File.WriteAllText(path, "#!/bin/sh\n" + body);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }
}
