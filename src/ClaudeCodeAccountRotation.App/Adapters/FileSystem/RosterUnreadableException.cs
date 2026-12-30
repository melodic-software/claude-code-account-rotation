namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal sealed class RosterUnreadableException : IOException
{
    public RosterUnreadableException()
    {
    }

    public RosterUnreadableException(string message)
        : base(message)
    {
    }

    public RosterUnreadableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
