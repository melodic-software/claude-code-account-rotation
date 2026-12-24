namespace ClaudeCodeAccountRotation.Core.Switching;

public enum ImportStep
{
    Planned,

    Staged,

    Exported,

    Swapped,

    Released,

    Patched,
}
