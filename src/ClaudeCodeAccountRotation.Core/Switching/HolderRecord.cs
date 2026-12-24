using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Switching;

public sealed record HolderRecord(
    SideName Side,
    RefreshTokenFingerprint Fingerprint,
    DateTimeOffset Since,
    MachineId? Machine = null,
    SessionFamilyId? SessionFamily = null)
{
    public TargetId Target(MachineId localMachine) => new(Machine ?? localMachine, Side);

    public SessionFamilyId EffectiveSessionFamily => SessionFamily ?? SessionFamilyId.Default;
}
