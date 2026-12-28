namespace ClaudeCodeAccountRotation.App.Tests.Adapters;

public abstract class ClaudeCliTestWorkspace : IDisposable
{
    protected string Root { get; } = Directory.CreateTempSubdirectory().FullName;

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing && Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }
    }
}
