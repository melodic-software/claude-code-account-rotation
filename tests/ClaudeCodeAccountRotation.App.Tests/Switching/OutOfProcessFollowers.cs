namespace ClaudeCodeAccountRotation.App.Tests.Switching;

[CollectionDefinition(Name)]
public sealed class OutOfProcessFollowers
{
    public const string Name = "out-of-process followers: one crash suite at a time, or the state-file watcher misses its time budget";

    private OutOfProcessFollowers()
    {
    }
}
