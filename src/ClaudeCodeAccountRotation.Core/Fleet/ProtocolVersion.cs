using System.Globalization;

namespace ClaudeCodeAccountRotation.Core.Fleet;

/// <summary>
/// Wire protocol version negotiated between rotation peers so release upgrades
/// do not break hand-offs unnecessarily while rejecting incompatible wire shapes.
/// </summary>
public readonly record struct ProtocolVersion(int Value)
{
    public static ProtocolVersion Current { get; } = new(2);

    public static ProtocolVersion MinimumCompatible { get; } = Current;

    public static ProtocolVersion LegacyDefault { get; } = new(1);

    public static Result<ProtocolVersion, string> Parse(int value) =>
        value < 1
            ? Result<ProtocolVersion, string>.Failure("protocol version must be a positive integer")
            : Result<ProtocolVersion, string>.Success(new ProtocolVersion(value));

    /// <summary>
    /// Interprets an optional wire value, mapping an absent field to
    /// <see cref="LegacyDefault"/> so unnegotiated pre-v2 peers are surfaced
    /// explicitly as v1 and refused until upgraded to a protocol-v2 build.
    /// </summary>
    public static ProtocolVersion FromWire(int? protocolVersion) =>
        protocolVersion is int explicitVersion ? new ProtocolVersion(explicitVersion) : LegacyDefault;

    public bool IsCompatibleWith(ProtocolVersion peer) =>
        Value >= MinimumCompatible.Value
        && peer.Value >= MinimumCompatible.Value
        && peer.Value <= Value;

    public override string ToString() => "v" + Value.ToString(CultureInfo.InvariantCulture);
}
