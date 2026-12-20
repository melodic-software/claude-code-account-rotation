using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.Core.Fleet;

/// <summary>
/// A fully qualified fleet execution target: one operating-system lane
/// (<see cref="Side"/>) on one host (<see cref="Machine"/>), formatted
/// canonically as <c>&lt;machine&gt;/&lt;side&gt;</c>.
/// </summary>
public sealed record TargetId(MachineId Machine, SideName Side)
{
    public string Slug => Machine.Value + "/" + Side.Value;

    public static Result<TargetId, string> Parse(string value) =>
        Parse(value, MachineId.Local);

    public static Result<TargetId, string> Parse(string value, MachineId defaultMachine)
    {
        ArgumentNullException.ThrowIfNull(value);
        int slash = value.IndexOf('/', StringComparison.Ordinal);
        if (slash < 0)
        {
            Result<MachineId, string> bareSide = MachineId.Parse(value);
            return bareSide.IsSuccess
                ? Result<TargetId, string>.Success(new TargetId(defaultMachine, new SideName(bareSide.Value.Value)))
                : Result<TargetId, string>.Failure("invalid side in target id: " + bareSide.Error);
        }

        if (value.IndexOf('/', slash + 1) >= 0)
        {
            return Result<TargetId, string>.Failure("a target id has at most one / separating machine and side");
        }

        Result<MachineId, string> machine = MachineId.Parse(value[..slash]);
        if (machine.IsFailure)
        {
            return Result<TargetId, string>.Failure("invalid machine in target id: " + machine.Error);
        }

        Result<MachineId, string> side = MachineId.Parse(value[(slash + 1)..]);
        if (side.IsFailure)
        {
            return Result<TargetId, string>.Failure("invalid side in target id: " + side.Error);
        }

        return Result<TargetId, string>.Success(new TargetId(machine.Value, new SideName(side.Value.Value)));
    }

    public override string ToString() => Slug;
}
