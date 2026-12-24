using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.Core.Switching;

public readonly record struct SideName(string Value)
{
    public static SideName Windows { get; } = new("windows");

    public static SideName Wsl { get; } = new("wsl");

    public static bool IsValidSegment(string? side) =>
        side is not null && MachineId.Parse(side).IsSuccess;

    public override string ToString() => Value;
}
