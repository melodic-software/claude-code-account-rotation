using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Switching;

/// <summary>
/// What <c>holder.json</c> says: which target took this account's pair out of its
/// slot, which pair it was, and since when.
/// <para>
/// The record is an index into the store, not the store's truth. Possession is
/// the truth for tokens; the record exists because possession is unobservable
/// from Windows exactly when the page needs it, with the distro off. When the
/// two disagree, the file wins: a slot holding a pair and a record naming a
/// side means the record is stale, and reconciliation drops it.
/// </para>
/// </summary>
public sealed record HolderRecord(
    SideName Side,
    RefreshTokenFingerprint Fingerprint,
    DateTimeOffset Since,
    MachineId? Machine = null,
    SessionFamilyId? SessionFamily = null)
{
    /// <summary>
    /// Resolves the holding target, defaulting an absent <see cref="Machine"/>
    /// (from single-machine records) to <paramref name="localMachine"/>.
    /// </summary>
    public TargetId Target(MachineId localMachine) => new(Machine ?? localMachine, Side);

    /// <summary>
    /// Resolves the session family held by this record, defaulting an absent
    /// <see cref="SessionFamily"/> (from legacy single-session records) to
    /// <see cref="SessionFamilyId.Default"/>.
    /// </summary>
    public SessionFamilyId EffectiveSessionFamily => SessionFamily ?? SessionFamilyId.Default;
}
