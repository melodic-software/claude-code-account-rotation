using System.Globalization;

namespace ClaudeCodeAccountRotation.Core.Fleet;

/// <summary>
/// Wire protocol version negotiated between rotation peers so release upgrades
/// do not break hand-offs unnecessarily while rejecting incompatible wire shapes.
/// </summary>
public readonly record struct ProtocolVersion(int Value)
{
    public static ProtocolVersion Current { get; } = new(2);

    public static ProtocolVersion MinimumCompatible { get; } = new(1);

    public static ProtocolVersion LegacyDefault { get; } = new(1);

    public static Result<ProtocolVersion, string> Parse(int value) =>
        value < 1
            ? Result<ProtocolVersion, string>.Failure("protocol version must be a positive integer")
            : Result<ProtocolVersion, string>.Success(new ProtocolVersion(value));

    /// <summary>
    /// Interprets an optional wire value, treating an absent field as
    /// <see cref="LegacyDefault"/> so peers predating protocol version headers
    /// remain readable during upgrades.
    /// </summary>
    public static ProtocolVersion FromWire(int? protocolVersion) =>
        protocolVersion is int explicitVersion ? new ProtocolVersion(explicitVersion) : LegacyDefault;

    public bool IsCompatibleWith(ProtocolVersion peer) =>
        Value >= MinimumCompatible.Value
        && peer.Value >= MinimumCompatible.Value
        && peer.Value <= Value;

    public override string ToString() => "v" + Value.ToString(CultureInfo.InvariantCulture);
}
