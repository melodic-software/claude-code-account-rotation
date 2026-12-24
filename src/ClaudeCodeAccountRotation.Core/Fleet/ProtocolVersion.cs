using System.Globalization;

namespace ClaudeCodeAccountRotation.Core.Fleet;

public readonly record struct ProtocolVersion(int Value)
{
    public static ProtocolVersion Current { get; } = new(2);

    public static ProtocolVersion MinimumCompatible { get; } = Current;

    public static ProtocolVersion LegacyDefault { get; } = new(1);

    public static Result<ProtocolVersion, string> Parse(int value) =>
        value < 1
            ? Result<ProtocolVersion, string>.Failure("protocol version must be a positive integer")
            : Result<ProtocolVersion, string>.Success(new ProtocolVersion(value));

    public static ProtocolVersion FromWire(int? protocolVersion) =>
        protocolVersion is int explicitVersion ? new ProtocolVersion(explicitVersion) : LegacyDefault;

    public bool IsCompatibleWith(ProtocolVersion peer) =>
        Value >= MinimumCompatible.Value
        && peer.Value >= MinimumCompatible.Value
        && peer.Value <= Value;

    public override string ToString() => "v" + Value.ToString(CultureInfo.InvariantCulture);
}
