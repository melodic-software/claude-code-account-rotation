using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.Core.Switching;

/// <summary>
/// One operating-system lane of one machine: for example <c>windows</c>,
/// <c>macos</c>, <c>linux</c>, or <c>wsl</c>. A side is never a machine.
/// <para>
/// Equality is the record struct's own, which compares <see cref="Value"/>
/// ordinally; stored side names are lowercase single segments matching
/// <see cref="TargetId"/> grammar, so no case-insensitive comparison is wanted.
/// </para>
/// </summary>
public readonly record struct SideName(string Value)
{
    /// <summary>The native Windows lane, which owns the store and is its only writer of slots.</summary>
    public static SideName Windows { get; } = new("windows");

    /// <summary>The WSL lane, which holds pairs in its own live directory and never writes a slot.</summary>
    public static SideName Wsl { get; } = new("wsl");

    /// <summary>
    /// Whether <paramref name="side"/> is a valid single-segment side name,
    /// using the same segment grammar enforced by <see cref="TargetId.Parse(string)"/>.
    /// </summary>
    public static bool IsValidSegment(string? side) =>
        side is not null && MachineId.Parse(side).IsSuccess;

    public override string ToString() => Value;
}
